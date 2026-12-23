namespace Prism.Gateway.Configuration;

/// <summary>Every section under <c>Prism:Gateway:</c> (design 07, section 5).</summary>
public sealed class PrismGatewayOptions
{
    /// <summary>The configuration root.</summary>
    public const string SectionName = "Prism:Gateway";

    /// <summary>Tenancy.</summary>
    public TenancyOptions Tenancy { get; set; } = new();

    /// <summary>The operator's connections, by name.</summary>
    public Dictionary<string, ConnectionOptions> Connections { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Corrections and additions to the catalogue, by <c>connection/model</c>.</summary>
    public Dictionary<string, CatalogueEntryOptions> Catalogue { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Routes: ordered model references, by name.</summary>
    public Dictionary<string, List<string>> Routes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Defaults by kind: a model reference or a route name.</summary>
    public Dictionary<string, string> Defaults { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The price table, by <c>connection/model</c>.</summary>
    public Dictionary<string, ModelPriceOptions> Prices { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The currency of every price and cost.</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>The deployment's retry policy.</summary>
    public RetryOptions Retry { get; set; } = new();

    /// <summary>Rate limits.</summary>
    public RateLimitOptions RateLimits { get; set; } = new();

    /// <summary>Quotas.</summary>
    public QuotaOptions Quotas { get; set; } = new();

    /// <summary>The usage recorder and retention.</summary>
    public UsageOptions Usage { get; set; } = new();

    /// <summary>Secrets.</summary>
    public SecretsOptions Secrets { get; set; } = new();

    /// <summary>Stores.</summary>
    public StoreOptions Stores { get; set; } = new();

    /// <summary>Telemetry.</summary>
    public TelemetryOptions Telemetry { get; set; } = new();

    /// <summary>Redaction.</summary>
    public RedactionOptions Redaction { get; set; } = new();
}

/// <summary>Single- or multi-tenant.</summary>
public enum TenancyMode
{
    /// <summary>Requests name their tenant.</summary>
    MultiTenant,

    /// <summary>One tenant, <c>default</c>.</summary>
    SingleTenant,
}

/// <summary><c>Prism:Gateway:Tenancy</c>.</summary>
public sealed class TenancyOptions
{
    /// <summary>Single- or multi-tenant.</summary>
    public TenancyMode Mode { get; set; } = TenancyMode.MultiTenant;

    /// <summary>Whether a tenant may have connections of its own.</summary>
    public bool AllowTenantConnections { get; set; } = true;

    /// <summary>Whether a tenant's connection may be plain HTTP, when it says so too.</summary>
    public bool AllowTenantInsecureTransport { get; set; }

    /// <summary>How long a tenant's effective settings and a host source's answers are cached.</summary>
    public TimeSpan SettingsCacheExpiry { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>An idle cached client is removed after this.</summary>
    public TimeSpan ClientIdleExpiry { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>At most this many cached clients.</summary>
    public int MaxCachedClients { get; set; } = 10_000;

    /// <summary>Switches to the single-tenant mode with the tenant <c>default</c>.</summary>
    /// <returns>These options.</returns>
    public TenancyOptions SingleTenant()
    {
        Mode = TenancyMode.SingleTenant;
        return this;
    }
}

/// <summary><c>Prism:Gateway:Connections:&lt;name&gt;</c>.</summary>
public sealed class ConnectionOptions
{
    /// <summary>The provider's identifier; defaults to the connection's name.</summary>
    public string? Provider { get; set; }

    /// <summary>The base address; defaults to the provider's.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The name of a secret; defaults to the connection's name.</summary>
    public string? Credential { get; set; }

    /// <summary>Permits an <c>http</c> endpoint.</summary>
    public bool AllowInsecureTransport { get; set; }

    /// <summary>Settings of the provider's schema. Nested settings are flattened with a colon.</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Defaults for every model of the connection.</summary>
    public ParameterOptions? Parameters { get; set; }

    /// <summary>The connection's own retry policy; a value left out is the deployment's.</summary>
    public RetryOptions? Retry { get; set; }

    /// <summary>Limits of one embedding request.</summary>
    public EmbeddingBatchOptions EmbeddingBatch { get; set; } = new();
}

/// <summary>Parameters in configuration.</summary>
public sealed class ParameterOptions
{
    /// <summary>Temperature.</summary>
    public float? Temperature { get; set; }

    /// <summary>Nucleus sampling.</summary>
    public float? TopP { get; set; }

    /// <summary>The output limit.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Stop sequences.</summary>
    public List<string>? StopSequences { get; set; }

    /// <summary>A seed.</summary>
    public long? Seed { get; set; }

    /// <summary>A reasoning effort, by name.</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>Provider-only options; each value is read as JSON, or as a string.</summary>
    public Dictionary<string, string> Additional { get; set; } = new(StringComparer.Ordinal);
}

/// <summary><c>Prism:Gateway:Connections:&lt;name&gt;:EmbeddingBatch</c>.</summary>
public sealed class EmbeddingBatchOptions
{
    /// <summary>Inputs in one request.</summary>
    public int MaxInputs { get; set; } = 128;

    /// <summary>Tokens in one request.</summary>
    public int MaxTokens { get; set; } = 100_000;

    /// <summary>Batches of one call in flight.</summary>
    public int Concurrency { get; set; } = 4;
}

/// <summary><c>Prism:Gateway:Catalogue:&lt;connection&gt;/&lt;model&gt;</c>.</summary>
public sealed class CatalogueEntryOptions
{
    /// <summary>Chat, Embedding or Rerank.</summary>
    public ModelKind? Kind { get; set; }

    /// <summary>Names of <see cref="ModelCapabilities"/>.</summary>
    public List<string>? Capabilities { get; set; }

    /// <summary>In tokens.</summary>
    public int? ContextWindow { get; set; }

    /// <summary>In tokens.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>For an embedding model.</summary>
    public int? EmbeddingDimensions { get; set; }

    /// <summary>Sizes the model can shorten to.</summary>
    public List<int>? ShortenedDimensions { get; set; }

    /// <summary>The tokenizer.</summary>
    public string? TokenizerId { get; set; }

    /// <summary>Defaults for this model, which win over the connection's.</summary>
    public ParameterOptions? Parameters { get; set; }
}

/// <summary><c>Prism:Gateway:Prices:&lt;connection&gt;/&lt;model&gt;</c>.</summary>
public sealed class ModelPriceOptions
{
    /// <summary>Required.</summary>
    public decimal? InputPerMillion { get; set; }

    /// <summary>Required for a chat model.</summary>
    public decimal? OutputPerMillion { get; set; }

    /// <summary>Falls back to the input price.</summary>
    public decimal? CachedInputPerMillion { get; set; }

    /// <summary>Falls back to the input price.</summary>
    public decimal? CacheWritePerMillion { get; set; }

    /// <summary>Units at nothing when left out.</summary>
    public decimal? PerThousandUnits { get; set; }
}

/// <summary><c>Prism:Gateway:Retry</c>, or a connection's <c>Retry</c>.</summary>
public sealed class RetryOptions
{
    /// <summary>From 1 to 10.</summary>
    public int? MaxAttempts { get; set; }

    /// <summary>Greater than zero.</summary>
    public TimeSpan? BaseDelay { get; set; }

    /// <summary>Not less than BaseDelay.</summary>
    public TimeSpan? MaxDelay { get; set; }

    /// <summary>Greater than zero.</summary>
    public TimeSpan? AttemptTimeout { get; set; }

    /// <summary>Not less than AttemptTimeout.</summary>
    public TimeSpan? TotalTimeout { get; set; }

    /// <summary>Applies these values over a base policy.</summary>
    /// <param name="basePolicy">The policy whose values stay where these are left out.</param>
    /// <returns>The policy.</returns>
    public ModelRetryPolicy ToPolicy(ModelRetryPolicy basePolicy) => new()
    {
        MaxAttempts = MaxAttempts ?? basePolicy.MaxAttempts,
        BaseDelay = BaseDelay ?? basePolicy.BaseDelay,
        MaxDelay = MaxDelay ?? basePolicy.MaxDelay,
        AttemptTimeout = AttemptTimeout ?? basePolicy.AttemptTimeout,
        TotalTimeout = TotalTimeout ?? basePolicy.TotalTimeout,
    };
}

/// <summary><c>Prism:Gateway:RateLimits</c>.</summary>
public sealed class RateLimitOptions
{
    /// <summary>The longest wait of an interactive call.</summary>
    public TimeSpan InteractiveMaxWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Tokens reserved for the output of a call that sets no output limit.</summary>
    public int OutputEstimate { get; set; } = 1024;

    /// <summary>Limits for each tenant on a connection.</summary>
    public Dictionary<string, ConnectionRateLimitOptions> Connections { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A connection's limits.</summary>
public sealed class ConnectionRateLimitOptions
{
    /// <summary>Requests a minute, for each tenant.</summary>
    public int? RequestsPerMinute { get; set; }

    /// <summary>Tokens a minute, for each tenant.</summary>
    public long? TokensPerMinute { get; set; }
}

/// <summary><c>Prism:Gateway:Quotas</c>.</summary>
public sealed class QuotaOptions
{
    /// <summary>Null: on when a store is registered.</summary>
    public bool? Enabled { get; set; }

    /// <summary>The oldest counters a check may use.</summary>
    public TimeSpan MaxStaleness { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The time allowed for one read of a tenant's counters.</summary>
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The share of a quota at which a warning is raised.</summary>
    public double WarningShare { get; set; } = 0.8;

    /// <summary>The deployment's default limits.</summary>
    public QuotaLimitOptions Defaults { get; set; } = new();
}

/// <summary>Quota limits in configuration.</summary>
public sealed class QuotaLimitOptions
{
    /// <summary>Tokens a day.</summary>
    public long? TokensPerDay { get; set; }

    /// <summary>Tokens a month.</summary>
    public long? TokensPerMonth { get; set; }

    /// <summary>Cost a day.</summary>
    public decimal? CostPerDay { get; set; }

    /// <summary>Cost a month.</summary>
    public decimal? CostPerMonth { get; set; }

    /// <summary>As <see cref="TenantQuotas"/>.</summary>
    /// <returns>The limits.</returns>
    public TenantQuotas ToQuotas() => new()
    {
        TokensPerDay = TokensPerDay, TokensPerMonth = TokensPerMonth, CostPerDay = CostPerDay, CostPerMonth = CostPerMonth,
    };
}

/// <summary><c>Prism:Gateway:Usage</c>.</summary>
public sealed class UsageOptions
{
    /// <summary>Records the channel holds.</summary>
    public int Capacity { get; set; } = 10_000;

    /// <summary>Records in one flush.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>The longest time a record waits for a flush.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest time a call waits for room in the channel.</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Tries of a failed append.</summary>
    public int AppendRetries { get; set; } = 5;

    /// <summary>Appends of different tenants at a time.</summary>
    public int FlushConcurrency { get; set; } = 4;

    /// <summary>The time allowed for the final flush.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Tries of a failed sink write.</summary>
    public int SinkRetries { get; set; } = 3;

    /// <summary>The time allowed to one sink write.</summary>
    public TimeSpan SinkTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Batches a sink's queue holds.</summary>
    public int SinkQueueCapacity { get; set; } = 100;

    /// <summary>Retention of records, in months.</summary>
    public int RetentionMonths { get; set; } = 13;

    /// <summary>The shortest retention a tenant may set.</summary>
    public int MinRetentionDays { get; set; } = 35;

    /// <summary>Retention of the daily roll-up, in months.</summary>
    public int DailyRetentionMonths { get; set; } = 36;

    /// <summary>How often the roll-up runs.</summary>
    public TimeSpan RollupInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How far a first roll-up looks back.</summary>
    public TimeSpan RollupLookback { get; set; } = TimeSpan.FromHours(48);
}

/// <summary><c>Prism:Gateway:Secrets</c>. Values for the default provider are read from configuration beside it.</summary>
public sealed class SecretsOptions
{
    /// <summary>The longest a credential is kept.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The time allowed for one read of a secret.</summary>
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary><c>Prism:Gateway:Stores</c>.</summary>
public sealed class StoreOptions
{
    /// <summary>The in-memory stores.</summary>
    public InMemoryStoreOptions InMemory { get; set; } = new();
}

/// <summary><c>Prism:Gateway:Stores:InMemory</c>.</summary>
public sealed class InMemoryStoreOptions
{
    /// <summary>The oldest records of a tenant are evicted past this.</summary>
    public int MaxRecordsPerTenant { get; set; } = 100_000;
}

/// <summary><c>Prism:Gateway:Telemetry</c>.</summary>
public sealed class TelemetryOptions
{
    /// <summary>The operator's consent to content on spans. The tenant must consent as well.</summary>
    public bool CaptureContent { get; set; }

    /// <summary>Adds the tenant as a metric dimension.</summary>
    public bool MetricsByTenant { get; set; }
}

/// <summary><c>Prism:Gateway:Redaction</c>.</summary>
public sealed class RedactionOptions
{
    /// <summary>Rewrites outbound text through the registered redactor.</summary>
    public bool Outbound { get; set; }

    /// <summary>The time allowed to the redactor for one call.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);
}
