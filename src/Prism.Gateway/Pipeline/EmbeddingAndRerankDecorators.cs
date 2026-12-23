using System.Diagnostics;
using Microsoft.Extensions.AI;
using Prism.Gateway.Catalogue;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Resolution;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Pipeline;

/// <summary>Splits the inputs of one call into requests the provider accepts, runs up to <c>Concurrency</c> at a time, and joins the
/// vectors in the order of the inputs (GW-PRV-9, design 02, section 9).</summary>
internal sealed class BatchingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, int maxInputs, int maxTokens, int concurrency, ITokenCounter counter)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    /// <summary>Inputs in order; a batch is closed when the next input would pass either limit. An input that alone passes the token limit
    /// goes in a batch of its own.</summary>
    public static List<(int Start, int Count)> Plan(IReadOnlyList<string> inputs, int maxInputs, int maxTokens, ITokenCounter counter)
    {
        var plan = new List<(int, int)>();
        var start = 0;
        var count = 0;
        var tokens = 0;
        for (var i = 0; i < inputs.Count; i++)
        {
            var t = counter.Count(inputs[i]);
            if (count > 0 && (count + 1 > maxInputs || tokens + t > maxTokens))
            {
                plan.Add((start, count));
                start = i;
                count = 0;
                tokens = 0;
            }

            count++;
            tokens += t;
        }

        if (count > 0)
        {
            plan.Add((start, count));
        }

        return plan;
    }

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        if (inputs.Count == 0)
        {
            return [];
        }

        var context = ModelCallContext.Current;
        var completed = context?.CompletedBatches ?? [];
        var plan = Plan(inputs, maxInputs, maxTokens, counter);
        using var failFast = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(concurrency);
        var tasks = new List<Task>();
        for (var index = 0; index < plan.Count; index++)
        {
            if (completed.ContainsKey(index))
            {
                continue;
            }

            var batchIndex = index;
            var (start, count) = plan[index];
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(failFast.Token);
                try
                {
                    var slice = new List<string>(count);
                    for (var i = start; i < start + count; i++)
                    {
                        slice.Add(inputs[i]);
                    }

                    var result = await base.GenerateAsync(slice, options, failFast.Token);
                    if (result.Count != count)
                    {
                        throw new ModelResponseException($"The provider returned {result.Count} vectors for {count} inputs.", context?.Model.Reference);
                    }

                    lock (completed)
                    {
                        completed[batchIndex] = result;
                        if (result.Usage is not null && context is not null)
                        {
                            context.PartialUsage.Add(result.Usage);
                        }
                    }
                }
                catch
                {
                    await failFast.CancelAsync();
                    throw;
                }
                finally
                {
                    gate.Release();
                }
            }, CancellationToken.None));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            var first = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!).FirstOrDefault(e => e is not OperationCanceledException);
            if (first is not null && !cancellationToken.IsCancellationRequested)
            {
                StreamStep.Rethrow(first);
            }

            throw;
        }

        var joined = new GeneratedEmbeddings<Embedding<float>>(inputs.Count);
        UsageDetails? usage = null;
        for (var index = 0; index < plan.Count; index++)
        {
            var result = completed[index];
            joined.AddRange(result);
            if (result.Usage is not null)
            {
                usage ??= new UsageDetails();
                usage.Add(result.Usage);
            }
        }

        joined.Usage = usage;
        return joined;
    }
}

/// <summary>Reserves for the whole call: one request for each batch, and the tokens of every input.</summary>
internal sealed class RateLimitingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, RateLimitAdmission admission, int maxInputs, int maxTokens, ITokenCounter counter)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        var batches = BatchingEmbeddingGenerator.Plan(inputs, maxInputs, maxTokens, counter).Count;
        double tokens = inputs.Sum(counter.Count);
        await admission.AdmitAsync(Math.Max(1, batches), tokens, ModelCallContext.Current, cancellationToken);
        try
        {
            var result = await base.GenerateAsync(inputs, options, cancellationToken);
            admission.Reconcile(tokens, result.Usage);
            return result;
        }
        catch
        {
            admission.GiveBack(tokens);
            throw;
        }
    }
}

/// <summary>Names the provider and the model of an embedding generator.</summary>
internal sealed class ModelMetadataEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, string providerId, Uri endpoint, ModelDescriptor model, TimeProvider time)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    private readonly EmbeddingGeneratorMetadata _metadata = new(providerId, endpoint, model.Reference.Model, model.EmbeddingDimensions);

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : base.GetService(serviceType, serviceKey);

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var context = ModelCallContext.Current;
        if (Activity.Current is { } activity && activity.Source.Name == GatewayTelemetryNames.SourceName && context is not null)
        {
            activity.SetTag(GatewayTelemetryNames.TenantId, context.Tenant);
            SpanTags.AddCallerTags(activity, context.Use.Tags);
        }

        var start = time.GetTimestamp();
        try
        {
            return await base.GenerateAsync(values, options, cancellationToken);
        }
        finally
        {
            if (context is not null)
            {
                context.InnerTime += time.GetElapsedTime(start);
            }
        }
    }
}

/// <summary>The retry policy of design 02, section 5, for embeddings.</summary>
internal sealed class RetryEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, RetryExecutor retry)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        return retry.ExecuteAsync(token => base.GenerateAsync(inputs, options, token), cancellationToken);
    }
}

/// <summary>Decorator 1 of the embedding pipeline.</summary>
internal sealed class QuotaEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, RequestScope scope)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public bool QuotasEnabled => scope.Services.Quotas.Enabled;

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(ResolvedRoute) ? scope.Route : base.GetService(serviceType, serviceKey);

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var span = scope.StartCallSpan();
        try
        {
            scope.CheckDeadline();
            await scope.Services.Quotas.AdmitAsync(scope, cancellationToken);
            var result = await base.GenerateAsync(values, options, cancellationToken);
            RequestScope.EndSpan(span, result.GetGatewayUsage(), null);
            return result;
        }
        catch (Exception ex)
        {
            RequestScope.EndSpan(span, null, ex);
            throw;
        }
    }
}

/// <summary>Decorator 2 of the embedding pipeline: one usage record for a call, whatever the number of batches.</summary>
internal sealed class UsageMeteringEmbeddingGenerator(ResolvedModel model, RequestScope scope) : IEmbeddingGenerator<string, Embedding<float>>
{
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        if (inputs.Count == 0)
        {
            throw new ModelRequestException("An embedding call needs at least one input.", model.Reference);
        }

        CallRequirements.CheckDimensions(model.Descriptor, options);
        var services = scope.Services;
        var start = services.Time.GetTimestamp();
        var context = new ModelCallContext { Tenant = scope.Tenant, Use = scope.Use, Model = model.Descriptor, Deadline = scope.Deadline };
        using var logScope = scope.BeginLogScope(model);
        var previous = ModelCallContext.Current;
        ModelCallContext.Current = context;
        ModelClientCache.Lease<IEmbeddingGenerator<string, Embedding<float>>>? lease = null;
        try
        {
            lease = await services.Cache.AcquireEmbeddingAsync(scope.Tenant, scope.Settings, model, cancellationToken);
            var result = await lease.Value.GenerateAsync(inputs, options, cancellationToken);
            var duration = services.Time.GetElapsedTime(start);
            var (record, usage) = UsageRecordFactory.Build(scope, model, context, result.Usage, 0, UsageOutcome.Succeeded, null, duration);
            await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
            (result.AdditionalProperties ??= [])[GatewayKeys.Usage] = usage;
            return result;
        }
        catch (Exception ex)
        {
            var surfaced = await MeteringFailures.RecordAsync(scope, model, context, ex, start, lease?.Key, 0, cancellationToken);
            if (ReferenceEquals(surfaced, ex))
            {
                throw;
            }

            throw surfaced;
        }
        finally
        {
            lease?.Dispose();
            ModelCallContext.Current = previous;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>Records failures of the embedding and reranking pipelines.</summary>
internal static class MeteringFailures
{
    public static async ValueTask<Exception> RecordAsync(RequestScope scope, ResolvedModel model, ModelCallContext context, Exception error, long start,
        ModelClientKey? key, long units, CancellationToken ct)
    {
        Exception surfaced = error switch
        {
            OperationCanceledException when ct.IsCancellationRequested => error,
            ModelException => error,
            _ => new ModelResponseException($"The provider package of '{model.Reference}' let an unexpected exception through.", model.Reference, error),
        };

        if (surfaced is ModelAuthenticationException && key is { } k)
        {
            scope.Services.Cache.Evict(k);
        }

        if (context.AttemptsSent == 0)
        {
            return surfaced;
        }

        var outcome = surfaced is OperationCanceledException ? UsageOutcome.Cancelled : UsageOutcome.Failed;
        var code = (surfaced as ModelException)?.Code ?? (surfaced is OperationCanceledException ? null : GatewayErrorCodes.BadResponse);
        var duration = scope.Services.Time.GetElapsedTime(start);
        var partial = context.PartialUsage.InputTokenCount is null && context.PartialUsage.OutputTokenCount is null ? null : context.PartialUsage;
        var (record, _) = UsageRecordFactory.Build(scope, model, context, partial, units, outcome, code, duration);
        await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
        return surfaced;
    }
}

/// <summary>Decorator 1 of the reranking pipeline.</summary>
internal sealed class QuotaReranker(IReranker inner, RequestScope scope) : IReranker
{
    public IReranker Inner => inner;

    public async ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct)
    {
        scope.CheckDeadline();
        await scope.Services.Quotas.AdmitAsync(scope, ct);
        return await inner.RerankAsync(query, documents, topN, ct);
    }
}

/// <summary>Decorator 2 of the reranking pipeline: one record, with the documents scored as units, and the span <c>rerank</c> that the gateway
/// emits itself, since <c>Microsoft.Extensions.AI</c> has no instrumentation for reranking.</summary>
internal sealed class UsageMeteringReranker(ResolvedModel model, RequestScope scope) : IReranker
{
    public async ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        using var span = scope.StartCallSpan();
        using var attempt = GatewayTelemetry.ActivitySource.StartActivity($"rerank {model.Reference.Model}", ActivityKind.Client);
        attempt?.SetTag("gen_ai.operation.name", "rerank");
        attempt?.SetTag("gen_ai.request.model", model.Reference.Model);
        attempt?.SetTag("prism.gateway.rerank.documents", documents.Count);
        var services = scope.Services;
        var start = services.Time.GetTimestamp();
        var context = new ModelCallContext { Tenant = scope.Tenant, Use = scope.Use, Model = model.Descriptor, Deadline = scope.Deadline };
        using var logScope = scope.BeginLogScope(model);
        var previous = ModelCallContext.Current;
        ModelCallContext.Current = context;
        ModelClientCache.Lease<IReranker>? lease = null;
        try
        {
            lease = await services.Cache.AcquireRerankerAsync(scope.Tenant, scope.Settings, model, ct);
            var response = await lease.Value.RerankAsync(query, documents, topN, ct);
            var ordered = response.Results.OrderByDescending(r => r.Score).ToList();
            if (topN is { } n && ordered.Count > n)
            {
                ordered = ordered.Take(n).ToList();
            }

            var duration = services.Time.GetElapsedTime(start);
            var (record, usage) = UsageRecordFactory.Build(scope, model, context, response.Usage, documents.Count, UsageOutcome.Succeeded, null, duration);
            await UsageRecordFactory.CommitAsync(scope, model, context, record, duration);
            RequestScope.EndSpan(span, usage, null);
            return response with { Results = ordered, GatewayUsage = usage };
        }
        catch (Exception ex)
        {
            var surfaced = await MeteringFailures.RecordAsync(scope, model, context, ex, start, lease?.Key, documents.Count, ct);
            RequestScope.EndSpan(span, null, surfaced);
            if (ReferenceEquals(surfaced, ex))
            {
                throw;
            }

            throw surfaced;
        }
        finally
        {
            lease?.Dispose();
            ModelCallContext.Current = previous;
        }
    }
}

/// <summary>The retry policy for reranking.</summary>
internal sealed class RetryReranker(IReranker inner, RetryExecutor retry) : IReranker
{
    public ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct) =>
        new(retry.ExecuteAsync(token => inner.RerankAsync(query, documents, topN, token).AsTask(), ct));
}

/// <summary>One request, and as tokens the documents and the query once for each document.</summary>
internal sealed class RateLimitingReranker(IReranker inner, RateLimitAdmission admission) : IReranker
{
    public async ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct)
    {
        var counter = Tokens.ApproximateTokenCounter.Instance;
        double tokens = documents.Sum(d => counter.Count(d) + counter.Count(query));
        await admission.AdmitAsync(1, tokens, ModelCallContext.Current, ct);
        try
        {
            var response = await inner.RerankAsync(query, documents, topN, ct);
            admission.Reconcile(tokens, response.Usage);
            return response;
        }
        catch
        {
            admission.GiveBack(tokens);
            throw;
        }
    }
}
