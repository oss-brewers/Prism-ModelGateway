using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Quotas;
using Prism.Gateway.Resolution;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Pipeline;

/// <summary>The singletons the per-request decorators use.</summary>
internal sealed class GatewayServices(
    ModelClientCache cache,
    IUsageRecorder recorder,
    PriceTable prices,
    GatewayTelemetry telemetry,
    TimeProvider time,
    ILogger<GatewayServices> logger,
    QuotaGate quotas)
{
    public ModelClientCache Cache => cache;
    public IUsageRecorder Recorder => recorder;
    public PriceTable Prices => prices;
    public GatewayTelemetry Telemetry => telemetry;
    public TimeProvider Time => time;
    public ILogger Logger => logger;
    public QuotaGate Quotas => quotas;
}

/// <summary>What the per-request decorators of one request share: the request and the descriptors of its route.</summary>
internal sealed class RequestScope(ModelRequest request, EffectiveTenantSettings settings, IReadOnlyList<ResolvedModel> models, GatewayServices services, ModelKind kind)
{
    public ModelRequest Request => request;
    public string Tenant => request.Tenant;
    public ModelUse Use => request.Use;
    public DateTimeOffset? Deadline => request.Deadline;
    public EffectiveTenantSettings Settings => settings;
    public IReadOnlyList<ResolvedModel> Models => models;
    public GatewayServices Services => services;
    public ModelKind Kind => kind;
    public ResolvedRoute Route { get; } = new(models.Select(m => m.Descriptor).ToList());

    /// <summary>Starts the span <c>prism.gateway.call</c>, a child of the caller's current activity.</summary>
    public Activity? StartCallSpan()
    {
        var activity = GatewayTelemetry.ActivitySource.StartActivity(GatewayTelemetryNames.CallSpan, ActivityKind.Internal);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag(GatewayTelemetryNames.TenantId, Tenant);
        activity.SetTag(GatewayTelemetryNames.Feature, Use.Feature);
        activity.SetTag(GatewayTelemetryNames.Lane, GatewayTelemetry.LaneName(Use.Lane));
        activity.SetTag(GatewayTelemetryNames.Connection, models[0].Reference.Connection);
        activity.SetTag("gen_ai.operation.name", GatewayTelemetry.OperationName(kind));
        activity.SetTag("gen_ai.request.model", request.Target.ToString());
        if (request.Target is ModelTarget.Route route)
        {
            activity.SetTag(GatewayTelemetryNames.Route, route.Name);
        }

        SpanTags.AddCallerTags(activity, Use.Tags);
        return activity;
    }

    /// <summary>Opens the log scope of one model's call (design 07, section 4): every record written beneath it, by any logger of the host, carries the
    /// tenant, the connection, the model, the feature, the run and the session where the request has them, and the trace of the current activity.</summary>
    public IDisposable? BeginLogScope(ResolvedModel model) => services.Logger.BeginScope(new CallLogScope(Tenant, model.Reference.Connection, model.Reference.Model, Use));

    /// <summary>A call that starts after the deadline fails at once, and nothing beneath is entered.</summary>
    public void CheckDeadline()
    {
        if (Deadline is { } deadline && services.Time.GetUtcNow() >= deadline)
        {
            throw new ModelTimeoutException("The call's deadline had passed before it started.", models[0].Reference);
        }
    }

    public static void EndSpan(Activity? activity, ModelCallUsage? usage, Exception? error)
    {
        if (activity is null)
        {
            return;
        }

        if (usage is not null)
        {
            activity.SetTag("gen_ai.response.model", usage.Model.Model);
            activity.SetTag(GatewayTelemetryNames.Attempts, usage.Attempts);
            activity.SetTag("gen_ai.usage.input_tokens", usage.InputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", usage.OutputTokens);
            if (usage.Cost is { } cost)
            {
                activity.SetTag("prism.gateway.cost", (double)cost);
            }
        }

        switch (error)
        {
            case null:
                activity.SetTag(GatewayTelemetryNames.Outcome, "succeeded");
                break;
            case OperationCanceledException:
                activity.SetTag(GatewayTelemetryNames.Outcome, "cancelled");
                break;
            default:
                var code = error is ModelException m ? m.Code : GatewayErrorCodes.BadResponse;
                activity.SetTag(GatewayTelemetryNames.Outcome, "failed");
                activity.SetTag("error.type", code);
                activity.SetStatus(ActivityStatusCode.Error, code);
                break;
        }
    }
}

/// <summary>Builds usage records and the usage returned to the caller (design 04, sections 2 and 3).</summary>
internal static class UsageRecordFactory
{
    public static (UsageRecord Record, ModelCallUsage Usage) Build(RequestScope scope, ResolvedModel model, ModelCallContext context, UsageDetails? usage,
        long units, UsageOutcome outcome, string? errorCode, TimeSpan duration)
    {
        var services = scope.Services;
        var now = services.Time.GetUtcNow();
        var input = usage?.InputTokenCount ?? 0;
        var output = usage?.OutputTokenCount ?? 0;
        var cached = usage?.CachedInputTokenCount ?? 0;
        var reasoning = usage?.ReasoningTokenCount ?? 0;
        var cacheWrite = usage?.AdditionalCounts is { } counts && counts.TryGetValue(GatewayKeys.CacheWriteTokens, out var w) ? w : 0;
        var reported = usage?.InputTokenCount is not null || usage?.OutputTokenCount is not null || units > 0;
        var table = services.Prices.Current;
        var cost = reported ? CostCalculator.Compute(table.Find(model.Reference), input, cached, cacheWrite, output, units) : null;
        var record = new UsageRecord
        {
            Id = Guid.CreateVersion7(now).ToString(),
            Tenant = scope.Tenant,
            Kind = scope.Kind,
            Connection = model.Reference.Connection,
            Provider = model.Connection.Provider.Id,
            Model = model.Reference.Model,
            InputTokens = input,
            OutputTokens = output,
            CachedInputTokens = cached,
            CacheWriteTokens = cacheWrite,
            ReasoningTokens = reasoning,
            Units = units,
            Cost = cost,
            Currency = cost is null ? null : table.Currency,
            PriceVersion = table.Version,
            Outcome = outcome,
            ErrorCode = errorCode,
            Attempts = context.AttemptsSent,
            Duration = duration,
            OccurredAt = now,
            Feature = scope.Use.Feature,
            Lane = scope.Use.Lane,
            Tags = scope.Use.Tags,
            TraceId = Activity.Current?.TraceId.ToString(),
        };
        var callUsage = new ModelCallUsage
        {
            Model = model.Reference,
            Attempts = context.AttemptsSent,
            InputTokens = input,
            OutputTokens = output,
            CachedInputTokens = cached,
            CacheWriteTokens = cacheWrite,
            ReasoningTokens = reasoning,
            Cost = cost,
            Currency = record.Currency,
            PriceVersion = table.Version,
            TokensReported = reported,
            Duration = duration,
        };
        return (record, callUsage);
    }

    /// <summary>Hands the record to the recorder and records the metrics. Never fails a call.</summary>
    public static async ValueTask CommitAsync(RequestScope scope, ResolvedModel model, ModelCallContext context, UsageRecord record, TimeSpan duration)
    {
        var services = scope.Services;
        var telemetry = services.Telemetry;
        var tags = telemetry.CallTags(scope.Tenant, GatewayTelemetry.OperationName(scope.Kind), model.Reference.ToString(), model.Reference.Connection, scope.Use.Feature, scope.Use.Lane);
        AddTokens(telemetry, tags, "input", record.InputTokens);
        AddTokens(telemetry, tags, "output", record.OutputTokens);
        AddTokens(telemetry, tags, "cached_input", record.CachedInputTokens);
        AddTokens(telemetry, tags, "cache_write", record.CacheWriteTokens);
        AddTokens(telemetry, tags, "reasoning", record.ReasoningTokens);
        if (record.Cost is { } cost)
        {
            var costTags = tags;
            costTags.Add("prism.gateway.currency", record.Currency);
            telemetry.Cost.Add((double)cost, costTags);
        }

        var overhead = duration - context.InnerTime - context.Backoff;
        if (overhead > TimeSpan.Zero && context.AttemptsSent > 0)
        {
            telemetry.CallOverhead.Record(overhead.TotalSeconds, tags);
        }

        if (record.Outcome == UsageOutcome.Failed)
        {
            Log.CallFailed(services.Logger, scope.Tenant, model.Reference.ToString(), scope.Use.Feature, record.ErrorCode ?? "unknown", record.Attempts, null);
        }

        try
        {
            await services.Recorder.RecordAsync(record, CancellationToken.None);
        }
        catch (Exception)
        {
            // The recorder never throws by contract; a defect here still fails no call.
        }
    }

    private static void AddTokens(GatewayTelemetry telemetry, TagList tags, string type, long count)
    {
        if (count <= 0)
        {
            return;
        }

        var typed = tags;
        typed.Add("prism.gateway.token.type", type);
        telemetry.Tokens.Add(count, typed);
    }
}
