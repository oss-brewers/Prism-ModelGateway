using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.RateLimiting;
using Prism.Gateway.Resolution;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Tokens;

namespace Prism.Gateway.Pipeline;

/// <summary>Builds decorators 4 to 9 of each kind once for a cache entry (design 02, sections 1, 9 and 10).</summary>
internal sealed class PipelineFactory(
    IOptionsMonitor<PrismGatewayOptions> options,
    RateLimiterRegistry rateLimits,
    GatewayTelemetry telemetry,
    TokenCounterRegistry tokenCounters,
    TimeProvider time,
    IRetryRandom random,
    ILoggerFactory loggers,
    IRedactor? redactor = null)
{
    private readonly ILogger _retryLogger = loggers.CreateLogger("Prism.Gateway.Pipeline");

    /// <summary>Content reaches a span only when the operator and the tenant both consent, and only content that passed the redactor
    /// (GW-SEC-5). A client whose captured content cannot be passed through the redactor captures none.</summary>
    public bool CaptureContent(EffectiveTenantSettings settings)
    {
        var current = options.CurrentValue;
        return current.Telemetry.CaptureContent && settings.Settings.CaptureContent && (redactor is null || current.Redaction.Outbound);
    }

    public IChatClient BuildChat(ConnectionContext context, ResolvedModel model, EffectiveTenantSettings settings, bool capture)
    {
        var provider = model.Connection.Provider as IChatModelProvider
            ?? throw new ModelCapabilityException(model.Reference, ModelCapabilities.None, $"The provider '{model.Connection.Provider.Id}' serves no chat models.");
        var current = options.CurrentValue;
        IChatClient client = provider.CreateChatClient(context, model.Descriptor);
        var admission = Admission(context.Tenant, model, settings);
        if (admission is not null)
        {
            client = new RateLimitingChatClient(client, admission, current.RateLimits.OutputEstimate);
        }

        client = new ModelMetadataChatClient(client, context.Tenant, model.Connection.Provider.Id, model.Connection.Endpoint, model.Descriptor, time);
        // No logger: the metering decorator logs a failed call once (design 07, section 4), and no log record carries content.
        client = new OpenTelemetryChatClient(client, NullLogger.Instance, GatewayTelemetryNames.SourceName)
        {
            EnableSensitiveData = capture,
        };
        if (redactor is not null && current.Redaction.Outbound)
        {
            client = new RedactionChatClient(client, redactor, context.Tenant, current.Redaction.Timeout, time);
        }

        current.Catalogue.TryGetValue(model.Reference.ToString(), out var entry);
        var parameters = new ParameterDefaults(Connections.ParameterConversion.ToParameters(entry?.Parameters), model.Connection.Parameters, model.Descriptor);
        return new RetryChatClient(client, Retry(model, admission is not null), parameters, time);
    }

    public IEmbeddingGenerator<string, Embedding<float>> BuildEmbedding(ConnectionContext context, ResolvedModel model, EffectiveTenantSettings settings, bool capture)
    {
        var provider = model.Connection.Provider as IEmbeddingModelProvider
            ?? throw new ModelCapabilityException(model.Reference, ModelCapabilities.None, $"The provider '{model.Connection.Provider.Id}' serves no embedding models.");
        var batch = model.Connection.EmbeddingBatch;
        var counter = tokenCounters.Get(model.Descriptor.TokenizerId);
        IEmbeddingGenerator<string, Embedding<float>> generator = provider.CreateEmbeddingGenerator(context, model.Descriptor);
        generator = new BatchingEmbeddingGenerator(generator, batch.MaxInputs, batch.MaxTokens, batch.Concurrency, counter);
        var admission = Admission(context.Tenant, model, settings);
        if (admission is not null)
        {
            generator = new RateLimitingEmbeddingGenerator(generator, admission, batch.MaxInputs, batch.MaxTokens, counter);
        }

        generator = new ModelMetadataEmbeddingGenerator(generator, model.Connection.Provider.Id, model.Connection.Endpoint, model.Descriptor, time);
        generator = new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(generator, NullLogger.Instance, GatewayTelemetryNames.SourceName)
        {
            EnableSensitiveData = capture,
        };
        return new RetryEmbeddingGenerator(generator, Retry(model, admission is not null));
    }

    public IReranker BuildReranker(ConnectionContext context, ResolvedModel model, EffectiveTenantSettings settings)
    {
        var provider = model.Connection.Provider as IRerankModelProvider
            ?? throw new ModelCapabilityException(model.Reference, ModelCapabilities.None, $"The provider '{model.Connection.Provider.Id}' serves no reranking models.");
        IReranker reranker = provider.CreateReranker(context, model.Descriptor);
        var admission = Admission(context.Tenant, model, settings);
        if (admission is not null)
        {
            reranker = new RateLimitingReranker(reranker, admission);
        }

        return new RetryReranker(reranker, Retry(model, admission is not null));
    }

    private RetryExecutor Retry(ResolvedModel model, bool hasRateLimiter) =>
        new(model.Connection.Retry, time, random, telemetry, _retryLogger, hasRateLimiter);

    /// <summary>The effective limit: the tenant's, which the narrowing rule keeps beneath the deployment's; on a connection of the tenant's own,
    /// the tenant's alone. No limit means no decorator.</summary>
    private RateLimitAdmission? Admission(string tenant, ResolvedModel model, EffectiveTenantSettings settings)
    {
        var current = options.CurrentValue;
        var connection = model.Connection.Name;
        current.RateLimits.Connections.TryGetValue(connection, out var deployment);
        settings.Settings.RateLimits.TryGetValue(connection, out var own);
        var isOwn = model.Connection.Definition.Origin == ConnectionOrigin.Tenant;
        var rpm = own?.RequestsPerMinute ?? (isOwn ? null : deployment?.RequestsPerMinute);
        var tpm = own?.TokensPerMinute ?? (isOwn ? null : deployment?.TokensPerMinute);
        if (rpm is null && tpm is null)
        {
            return null;
        }

        var buckets = rateLimits.Get(tenant, connection, rpm, tpm);
        return new RateLimitAdmission(buckets, current.RateLimits.InteractiveMaxWait, time, telemetry, connection);
    }
}
