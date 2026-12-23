using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Prism.Gateway.Catalogue;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Resolution;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Pipeline;

/// <summary>Decorator 1, outermost and always present: refuses a call when the deadline has passed or the tenant's quota is used up
/// (GW-QTA-1, GW-QTA-2). It also opens the span of the request. With no store, quotas are off and it admits every call.</summary>
internal sealed class QuotaChatClient(IChatClient inner, RequestScope scope) : DelegatingChatClient(inner)
{
    /// <summary>Whether this decorator checks quotas, which needs a store.</summary>
    public bool QuotasEnabled => scope.Services.Quotas.Enabled;

    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType == typeof(ResolvedRoute))
        {
            return scope.Route;
        }

        if (serviceKey is null && serviceType == typeof(ChatClientMetadata))
        {
            var first = scope.Models[0];
            return new ChatClientMetadata(first.Connection.Provider.Id, first.Connection.Endpoint, first.Reference.Model);
        }

        return base.GetService(serviceType, serviceKey);
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var span = scope.StartCallSpan();
        try
        {
            scope.CheckDeadline();
            await scope.Services.Quotas.AdmitAsync(scope, cancellationToken);
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            RequestScope.EndSpan(span, response.GetGatewayUsage(), null);
            return response;
        }
        catch (Exception ex)
        {
            RequestScope.EndSpan(span, null, ex);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var span = scope.StartCallSpan();
        ModelCallUsage? usage = null;
        Exception? error = null;
        try
        {
            try
            {
                scope.CheckDeadline();
                await scope.Services.Quotas.AdmitAsync(scope, cancellationToken);
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }

            var enumerator = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    var step = await StreamStep.MoveNextAsync(enumerator);
                    if (step.Error is not null)
                    {
                        error = step.Error;
                        StreamStep.Rethrow(step.Error);
                    }

                    if (!step.HasValue)
                    {
                        break;
                    }

                    usage ??= enumerator.Current.GetGatewayUsage();
                    yield return enumerator.Current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }
        }
        finally
        {
            RequestScope.EndSpan(span, usage, error);
        }
    }
}

/// <summary>Decorator 2, present only when the route has more than one model: tries the next model when the one before failed after its
/// retries with a failure that may pass. Never after the first update of a stream (GW-RES-3, design 02, section 6).</summary>
internal sealed class FallbackChatClient : IChatClient
{
    private readonly IReadOnlyList<UsageMeteringChatClient> _models;
    private readonly RequestScope _scope;

    public FallbackChatClient(IReadOnlyList<UsageMeteringChatClient> models, RequestScope scope)
    {
        _models = models;
        _scope = scope;
    }

    public IReadOnlyList<UsageMeteringChatClient> Models => _models;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var candidates = Candidates(list, options, streaming: false, out var failedOver);
        for (var i = 0; i < candidates.Count; i++)
        {
            var client = candidates[i];
            FallbackCallState.Current = new FallbackCallState { HasNext = i < candidates.Count - 1 && !DeadlinePassed() };
            try
            {
                var response = await client.GetResponseAsync(list, options, cancellationToken);
                Restamp(response.AdditionalProperties, failedOver);
                return response;
            }
            catch (ModelException ex) when (FallbackRules.IsPassable(ex) && i < candidates.Count - 1 && !DeadlinePassed() && !cancellationToken.IsCancellationRequested)
            {
                OnFallback(client.Model, candidates[i + 1].Model, ex, failedOver);
            }
            finally
            {
                FallbackCallState.Current = null;
            }
        }

        throw new InvalidOperationException("A route has at least one model.");
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var candidates = Candidates(list, options, streaming: true, out var failedOver);
        for (var i = 0; i < candidates.Count; i++)
        {
            var client = candidates[i];
            var hasNext = i < candidates.Count - 1;
            FallbackCallState.Current = new FallbackCallState { HasNext = hasNext && !DeadlinePassed() };
            var delivered = false;
            Exception? failure = null;
            var enumerator = client.GetStreamingResponseAsync(list, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    FallbackCallState.Current = new FallbackCallState { HasNext = hasNext && !delivered && !DeadlinePassed() };
                    var step = await StreamStep.MoveNextAsync(enumerator);
                    if (step.Error is not null)
                    {
                        failure = step.Error;
                        break;
                    }

                    if (!step.HasValue)
                    {
                        yield break;
                    }

                    delivered = true;
                    var update = enumerator.Current;
                    if (failedOver.Count > 0)
                    {
                        Restamp(update.AdditionalProperties, failedOver);
                    }

                    yield return update;
                }
            }
            finally
            {
                FallbackCallState.Current = null;
                await enumerator.DisposeAsync();
            }

            if (delivered || !hasNext || failure is not ModelException model || !FallbackRules.IsPassable(model) || DeadlinePassed() || cancellationToken.IsCancellationRequested)
            {
                StreamStep.Rethrow(failure);
            }

            OnFallback(client.Model, candidates[i + 1].Model, (ModelException)failure, failedOver);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : _models[0].GetService(serviceType, serviceKey);

    public void Dispose()
    {
        // The client of a request owns nothing: the cache disposes the cached parts.
    }

    /// <summary>The models that can serve the call. A model that lacks what the call needs is skipped and counted as a fallback that did not answer.</summary>
    private List<UsageMeteringChatClient> Candidates(IList<ChatMessage> messages, ChatOptions? options, bool streaming, out List<ModelRef> failedOver)
    {
        failedOver = [];
        var needs = CallRequirements.Of(messages, options, streaming);
        var candidates = new List<UsageMeteringChatClient>(_models.Count);
        foreach (var model in _models)
        {
            if (CallRequirements.FirstMissing(model.Model.Descriptor, needs) == ModelCapabilities.None)
            {
                candidates.Add(model);
            }
            else if (candidates.Count == 0)
            {
                failedOver.Add(model.Model.Reference);
            }
        }

        if (candidates.Count == 0)
        {
            CallRequirements.Check(_models[0].Model.Descriptor, needs);
        }

        if (failedOver.Count > 0)
        {
            _scope.Services.Telemetry.Fallbacks.Add(failedOver.Count);
        }

        return candidates;
    }

    private void OnFallback(ResolvedModel from, ResolvedModel to, ModelException failure, List<ModelRef> failedOver)
    {
        failedOver.Add(from.Reference);
        _scope.Services.Telemetry.Fallbacks.Add(1, new KeyValuePair<string, object?>("error.type", failure.Code));
        Activity.Current?.AddEvent(new ActivityEvent(GatewayTelemetryNames.FallbackEvent, tags: new ActivityTagsCollection
        {
            ["prism.gateway.fallback.from"] = from.Reference.ToString(),
            ["prism.gateway.fallback.to"] = to.Reference.ToString(),
            ["error.type"] = failure.Code,
        }));
        Log.Fallback(_scope.Services.Logger, from.Reference.ToString(), to.Reference.ToString(), failure.Code);
    }

    private static void Restamp(AdditionalPropertiesDictionary? properties, List<ModelRef> failedOver)
    {
        if (failedOver.Count == 0 || properties is null || !properties.TryGetValue(GatewayKeys.Usage, out var value) || value is not ModelCallUsage usage)
        {
            return;
        }

        properties[GatewayKeys.Usage] = usage with { FailedOver = [.. failedOver] };
    }

    private bool DeadlinePassed() => _scope.Deadline is { } deadline && _scope.Services.Time.GetUtcNow() >= deadline;
}

/// <summary>Decorator 3, one for each model of the route: checks what the call needs against the model, takes the model's pipeline from
/// the cache at the start of each call, and makes one usage record for each model that was tried, attaching <see cref="ModelCallUsage"/>
/// to the response (GW-USE-1, GW-API-9).</summary>
internal sealed class UsageMeteringChatClient(ResolvedModel model, RequestScope scope) : IChatClient
{
    public ResolvedModel Model => model;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        CallRequirements.Check(model.Descriptor, CallRequirements.Of(list, options, streaming: false));
        var services = scope.Services;
        var start = services.Time.GetTimestamp();
        var context = NewContext();
        using var logScope = scope.BeginLogScope(model);
        var previous = ModelCallContext.Current;
        ModelCallContext.Current = context;
        ModelClientCache.Lease<IChatClient>? lease = null;
        try
        {
            lease = await services.Cache.AcquireChatAsync(scope.Tenant, scope.Settings, model, cancellationToken);
            var response = await lease.Value.GetResponseAsync(list, options, cancellationToken);
            var duration = services.Time.GetElapsedTime(start);
            var (record, usage) = UsageRecordFactory.Build(scope, model, context, response.Usage, 0, UsageOutcome.Succeeded, null, duration);
            await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
            (response.AdditionalProperties ??= [])[GatewayKeys.Usage] = usage;
            return response;
        }
        catch (Exception ex)
        {
            var mapped = await OnFailureAsync(ex, context, null, start, lease, cancellationToken);
            if (ReferenceEquals(mapped, ex))
            {
                throw;
            }

            throw mapped;
        }
        finally
        {
            lease?.Dispose();
            ModelCallContext.Current = previous;
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        CallRequirements.Check(model.Descriptor, CallRequirements.Of(list, options, streaming: true));
        var services = scope.Services;
        var start = services.Time.GetTimestamp();
        var context = NewContext();
        using var logScope = scope.BeginLogScope(model);
        var previous = ModelCallContext.Current;
        ModelClientCache.Lease<IChatClient>? lease = null;
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        var usage = new UsageDetails();
        var reported = false;
        var ended = false;
        ChatResponseUpdate? last = null;
        try
        {
            ModelCallContext.Current = context;
            Exception? acquireError = null;
            try
            {
                lease = await services.Cache.AcquireChatAsync(scope.Tenant, scope.Settings, model, cancellationToken);
                enumerator = lease.Value.GetStreamingResponseAsync(list, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
            catch (Exception ex)
            {
                acquireError = ex;
            }

            if (acquireError is not null)
            {
                ended = true;
                StreamStep.Rethrow(await OnFailureAsync(acquireError, context, null, start, lease, cancellationToken));
            }

            while (true)
            {
                ModelCallContext.Current = context;
                var step = await StreamStep.MoveNextAsync(enumerator!);
                if (step.Error is not null)
                {
                    ended = true;
                    StreamStep.Rethrow(await OnFailureAsync(step.Error, context, reported ? usage : null, start, lease, cancellationToken));
                }

                if (!step.HasValue)
                {
                    break;
                }

                var update = enumerator!.Current;
                last = update;
                ModelCallContext.Current = previous;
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

            ended = true;
            var duration = services.Time.GetElapsedTime(start);
            var (record, callUsage) = UsageRecordFactory.Build(scope, model, context, reported ? usage : null, 0, UsageOutcome.Succeeded, null, duration);
            await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
            // No message id: Microsoft.Extensions.AI 11 puts the properties of an update with a message id on the message, and those of one
            // without on the assembled response, where GetGatewayUsage() reads them (probe P3; logged in STATUS.md, section 4).
            var final = new ChatResponseUpdate
            {
                ResponseId = last?.ResponseId,
                ModelId = last?.ModelId,
                AdditionalProperties = new() { [GatewayKeys.Usage] = callUsage },
            };
            ModelCallContext.Current = previous;
            yield return final;
        }
        finally
        {
            ModelCallContext.Current = previous;
            if (!ended && context.AttemptsSent > 0)
            {
                // The consumer stopped reading before the end.
                var duration = services.Time.GetElapsedTime(start);
                var (record, _) = UsageRecordFactory.Build(scope, model, context, reported ? usage : null, 0, UsageOutcome.Cancelled, null, duration);
                await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
            }

            if (enumerator is not null)
            {
                await enumerator.DisposeAsync();
            }

            lease?.Dispose();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
        // The client of a request owns nothing: the cache disposes the cached parts.
    }

    private ModelCallContext NewContext() => new()
    {
        Tenant = scope.Tenant,
        Use = scope.Use,
        Model = model.Descriptor,
        Deadline = scope.Deadline,
    };

    /// <summary>Records a failure that reached a provider, and maps an exception that is neither a <see cref="ModelException"/> nor the
    /// caller's cancellation to <see cref="ModelResponseException"/>: it is a defect of a provider package.</summary>
    private async ValueTask<Exception> OnFailureAsync(Exception error, ModelCallContext context, UsageDetails? usage, long start,
        ModelClientCache.Lease<IChatClient>? lease, CancellationToken ct)
    {
        var services = scope.Services;
        Exception surfaced = error switch
        {
            OperationCanceledException when ct.IsCancellationRequested => error,
            ModelException => error,
            _ => new ModelResponseException($"The provider package of '{model.Reference}' let an unexpected exception through.", model.Reference, error),
        };

        if (surfaced is ModelAuthenticationException && lease is not null)
        {
            services.Cache.Evict(lease.Key);
            Log.CredentialRefused(services.Logger, model.Reference.Connection, scope.Tenant);
        }

        if (context.AttemptsSent == 0)
        {
            return surfaced; // nothing reached a provider: no record
        }

        UsageOutcome outcome;
        string? code = null;
        if (surfaced is OperationCanceledException)
        {
            outcome = UsageOutcome.Cancelled;
        }
        else
        {
            code = (surfaced as ModelException)?.Code ?? GatewayErrorCodes.BadResponse;
            outcome = FallbackCallState.Current?.HasNext == true && FallbackRules.IsPassable(surfaced) ? UsageOutcome.FailedOver : UsageOutcome.Failed;
        }

        var duration = services.Time.GetElapsedTime(start);
        var (record, _) = UsageRecordFactory.Build(scope, model, context, usage ?? (context.PartialUsage.InputTokenCount is null ? null : context.PartialUsage), 0, outcome, code, duration);
        await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
        return surfaced;
    }
}
