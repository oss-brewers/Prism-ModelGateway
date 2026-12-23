using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.RateLimiting;
using Prism.Gateway.Tokens;

namespace Prism.Gateway.Pipeline;

/// <summary>Admission against the buckets of one tenant on one connection, with lanes (design 02, section 8).</summary>
internal sealed class RateLimitAdmission(RateLimitBuckets buckets, TimeSpan interactiveMaxWait, TimeProvider time, GatewayTelemetry telemetry, string connection)
{
    private static readonly TimeSpan BackgroundYield = TimeSpan.FromMilliseconds(50);

    /// <summary>Waits until one or more requests and the estimated tokens are admitted, or refuses. Arms the attempt's clock on admission.</summary>
    public async ValueTask AdmitAsync(double requests, double tokens, ModelCallContext? context, CancellationToken ct)
    {
        var lane = context?.Use.Lane ?? ModelLane.Interactive;
        var waited = TimeSpan.Zero;
        var interactive = lane == ModelLane.Interactive;
        if (interactive)
        {
            buckets.EnterInteractiveWait();
        }

        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (buckets)
                {
                    wait = Max(buckets.Requests?.WaitFor(requests) ?? TimeSpan.Zero, buckets.Tokens?.WaitFor(tokens) ?? TimeSpan.Zero);
                    if (wait == TimeSpan.Zero && (interactive || buckets.InteractiveWaiting == 0))
                    {
                        buckets.Requests?.Take(requests);
                        buckets.Tokens?.Take(tokens);
                        break;
                    }
                }

                if (wait == TimeSpan.Zero)
                {
                    wait = BackgroundYield; // interactive calls go first
                }

                if (interactive && waited + wait > interactiveMaxWait)
                {
                    Refuse(context, waited + wait);
                }

                if (context?.Deadline is { } deadline && time.GetUtcNow() + wait > deadline)
                {
                    Refuse(context, wait);
                }

                Activity.Current?.AddEvent(new ActivityEvent(GatewayTelemetryNames.RateLimitWaitEvent,
                    tags: new ActivityTagsCollection { ["prism.gateway.ratelimit.wait_ms"] = wait.TotalMilliseconds }));
                await Task.Delay(wait, time, ct);
                waited += wait;
            }
        }
        finally
        {
            if (interactive)
            {
                buckets.LeaveInteractiveWait();
            }
        }

        if (waited > TimeSpan.Zero)
        {
            telemetry.RateLimitWaits.Record(waited.TotalSeconds, new KeyValuePair<string, object?>(GatewayTelemetryNames.Connection, connection));
        }

        if (context is not null)
        {
            context.RateLimitWait += waited;
            context.AttemptsSent++;
            context.StartAttemptClock();
        }
    }

    /// <summary>Replaces the estimate with the reported tokens; a response with no usage keeps the estimate.</summary>
    public void Reconcile(double estimate, UsageDetails? usage)
    {
        if (buckets.Tokens is null || usage?.InputTokenCount is null && usage?.OutputTokenCount is null)
        {
            return;
        }

        var actual = (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
        buckets.Tokens.Adjust(estimate - actual);
    }

    /// <summary>An attempt that fails keeps its request and gives its tokens back.</summary>
    public void GiveBack(double tokens) => buckets.Tokens?.Adjust(tokens);

    private void Refuse(ModelCallContext? context, TimeSpan wait)
    {
        if (context is not null)
        {
            context.RefusedByRateLimit = true;
        }

        telemetry.RateLimitRefusals.Add(1, new KeyValuePair<string, object?>(GatewayTelemetryNames.Connection, connection));
        throw new ModelThrottledException($"The gateway's rate limit for the connection '{connection}' is reached.", context?.Model.Reference, wait);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

/// <summary>Decorator 8: requests and tokens a minute for one tenant on one connection, with lanes (GW-RES-5).</summary>
internal sealed class RateLimitingChatClient(IChatClient inner, RateLimitAdmission admission, int outputEstimate) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var estimate = Estimate(list, options);
        await admission.AdmitAsync(1, estimate, ModelCallContext.Current, cancellationToken);
        try
        {
            var response = await base.GetResponseAsync(list, options, cancellationToken);
            admission.Reconcile(estimate, response.Usage);
            return response;
        }
        catch
        {
            admission.GiveBack(estimate);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var estimate = Estimate(list, options);
        await admission.AdmitAsync(1, estimate, ModelCallContext.Current, cancellationToken);
        var usage = new UsageDetails();
        var reported = false;
        var completed = false;
        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
            {
                yield return update;
                foreach (var content in update.Contents)
                {
                    if (content is UsageContent u)
                    {
                        usage.Add(u.Details);
                        reported = true;
                    }
                }
            }

            completed = true;
        }
        finally
        {
            if (completed || reported)
            {
                admission.Reconcile(estimate, reported ? usage : null);
            }
            else
            {
                admission.GiveBack(estimate);
            }
        }
    }

    private double Estimate(IList<ChatMessage> messages, ChatOptions? options) =>
        ApproximateTokenCounter.Instance.Count(messages, options) + (options?.MaxOutputTokens ?? outputEstimate);
}

/// <summary>Decorator 7: names the provider and the model where a provider's client does not, puts the tenant and the caller's tags on
/// the span of the attempt, and raises the failure of a stream that was cut off (GW-RES-7).</summary>
internal sealed class ModelMetadataChatClient(IChatClient inner, string tenant, string providerId, Uri endpoint, ModelDescriptor model, TimeProvider time)
    : DelegatingChatClient(inner)
{
    private readonly ChatClientMetadata _metadata = new(providerId, endpoint, model.Reference.Model);

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(ChatClientMetadata) ? _metadata : base.GetService(serviceType, serviceKey);

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Annotate();
        var context = ModelCallContext.Current;
        var start = time.GetTimestamp();
        try
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            response.ModelId ??= model.Reference.Model;
            return response;
        }
        finally
        {
            if (context is not null)
            {
                context.InnerTime += time.GetElapsedTime(start);
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Annotate();
        var context = ModelCallContext.Current;
        var any = false;
        var finished = false;
        var enumerator = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                var start = time.GetTimestamp();
                var step = await StreamStep.MoveNextAsync(enumerator);
                if (context is not null)
                {
                    context.InnerTime += time.GetElapsedTime(start);
                }

                if (step.Error is not null)
                {
                    StreamStep.Rethrow(step.Error);
                }

                if (!step.HasValue)
                {
                    break;
                }

                var update = enumerator.Current;
                any = true;
                finished |= update.FinishReason is not null;
                update.ModelId ??= model.Reference.Model;
                yield return update;
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        if (!any)
        {
            throw new ModelUnavailableException($"The stream of the model '{model.Reference}' ended before its first update.", model.Reference);
        }

        if (!finished)
        {
            throw new ModelResponseException($"The stream of the model '{model.Reference}' ended without a finish reason: the answer was cut off.", model.Reference);
        }
    }

    private void Annotate()
    {
        var activity = Activity.Current;
        if (activity is null || activity.Source.Name != GatewayTelemetryNames.SourceName)
        {
            return;
        }

        activity.SetTag(GatewayTelemetryNames.TenantId, tenant);
        var tags = ModelCallContext.Current?.Use.Tags;
        if (tags is not null)
        {
            SpanTags.AddCallerTags(activity, tags);
        }
    }
}

/// <summary>Decorator 5, optional: rewrites outbound text through the registered redactor, on a copy of the messages (GW-SEC-6).</summary>
internal sealed class RedactionChatClient(IChatClient inner, IRedactor redactor, string tenant, TimeSpan timeout, TimeProvider time) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await base.GetResponseAsync(await RedactAsync(messages, cancellationToken), options, cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var redacted = await RedactAsync(messages, cancellationToken);
        await foreach (var update in base.GetStreamingResponseAsync(redacted, options, cancellationToken))
        {
            yield return update;
        }
    }

    private async Task<List<ChatMessage>> RedactAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        var context = new RedactionContext(RedactionPurpose.ModelCall, tenant);
        try
        {
            return await Task.Run(() => messages.Select(m => Redact(m, context)).ToList(), ct).WaitAsync(timeout, time, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new GatewayUnavailableException("The redactor failed, so the call was not sent. Unredacted text is never sent in its place.", ex);
        }
    }

    private ChatMessage Redact(ChatMessage message, RedactionContext context)
    {
        if (!message.Contents.Any(c => c is TextContent))
        {
            return message;
        }

        var copy = message.Clone();
        copy.Contents = message.Contents.Select(c => c is TextContent text ? new TextContent(redactor.Redact(text.Text, context)) : c).ToList();
        return copy;
    }
}

/// <summary>Writes the caller's tags as span attributes (design 07, section 2). The values of <c>Extra</c> are not written.</summary>
internal static class SpanTags
{
    public static void AddCallerTags(Activity activity, ModelCallTags tags)
    {
        if (tags.RunId is not null)
        {
            activity.SetTag(GatewayTelemetryNames.RunId, tags.RunId);
        }

        if (tags.SessionId is not null)
        {
            activity.SetTag(GatewayTelemetryNames.SessionId, tags.SessionId);
        }

        if (tags.Agent is not null)
        {
            activity.SetTag(GatewayTelemetryNames.TagPrefix + "agent", tags.Agent);
        }

        if (tags.Step is not null)
        {
            activity.SetTag(GatewayTelemetryNames.TagPrefix + "step", tags.Step);
        }

        if (tags.UserId is not null)
        {
            activity.SetTag(GatewayTelemetryNames.TagPrefix + "user", tags.UserId);
        }

        if (tags.ResourceId is not null)
        {
            activity.SetTag(GatewayTelemetryNames.TagPrefix + "resource", tags.ResourceId);
        }
    }
}
