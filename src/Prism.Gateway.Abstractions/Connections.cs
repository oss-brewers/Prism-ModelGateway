using Prism.Gateway.Hosting;

namespace Prism.Gateway;

/// <summary>A connection: a provider, an endpoint, settings and a reference to a credential, under a name (design 03, section 2).</summary>
public sealed record ConnectionDefinition
{
    /// <summary>Letters, digits and hyphens; lower case.</summary>
    public required string Name { get; init; }

    /// <summary>An <c>IModelProvider.Id</c>.</summary>
    public required string Provider { get; init; }

    /// <summary>Null: the provider's default.</summary>
    public Uri? Endpoint { get; init; }

    /// <summary>Settings of the provider's schema.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    /// <summary>A reference, never a value.</summary>
    public SecretReference? Credential { get; init; }

    /// <summary>Plain HTTP needs this, on this connection (GW-SEC-4).</summary>
    public bool AllowInsecureTransport { get; init; }

    /// <summary>Defaults for every model of the connection.</summary>
    public ModelParameters? Parameters { get; init; }

    /// <summary>Null: the deployment's policy.</summary>
    public ModelRetryPolicy? Retry { get; init; }

    /// <summary>Where the connection came from.</summary>
    public ConnectionOrigin Origin { get; init; }

    /// <summary>True when the endpoint was supplied by a tenant, so that it passes the endpoint guard (design 06, section 7).</summary>
    public bool EndpointFromTenant { get; init; }

    /// <summary>Changes whenever the definition changes.</summary>
    public required string Version { get; init; }
}

/// <summary>Where a connection came from.</summary>
public enum ConnectionOrigin
{
    /// <summary>The operator's configuration.</summary>
    Deployment,

    /// <summary>The tenant's settings.</summary>
    Tenant,

    /// <summary>The host's <see cref="IConnectionSource"/>.</summary>
    Host,
}

/// <summary>The result of checking a connection (GW-PRV-8). A failure of the provider is a result, not an exception.</summary>
public sealed record ConnectionCheck
{
    /// <summary>The connection.</summary>
    public required string Connection { get; init; }

    /// <summary>An answer of any kind came from the endpoint.</summary>
    public required bool Reachable { get; init; }

    /// <summary>The credential was accepted.</summary>
    public required bool Authenticated { get; init; }

    /// <summary>The stable code of the failure, such as <c>model.auth_failed</c>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Safe to show: no credential, no address inside a tenant's network.</summary>
    public string? Detail { get; init; }

    /// <summary>Where the provider lists its models.</summary>
    public int? ModelsFound { get; init; }

    /// <summary>How long the check took.</summary>
    public required TimeSpan Duration { get; init; }
}

/// <summary>A tenant's own settings, layered over the deployment's (design 06, section 2). They can only narrow.</summary>
public sealed record TenantModelSettings
{
    /// <summary>No settings: the deployment's.</summary>
    public static TenantModelSettings Empty { get; } = new();

    /// <summary>By connection name: a connection of the tenant's own, or an overlay that gives a deployment's connection the tenant's credential.</summary>
    public IReadOnlyDictionary<string, TenantConnection> Connections { get; init; } = new Dictionary<string, TenantConnection>();

    /// <summary>Null: every connection the deployment permits the tenant.</summary>
    public IReadOnlyList<string>? PermittedConnections { get; init; }

    /// <summary><c>connection/model</c> or <c>connection/*</c>; null: every model.</summary>
    public IReadOnlyList<string>? PermittedModels { get; init; }

    /// <summary>By route name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ModelRef>> Routes { get; init; } = new Dictionary<string, IReadOnlyList<ModelRef>>();

    /// <summary>The default model of a kind.</summary>
    public IReadOnlyDictionary<ModelKind, ModelRef> Defaults { get; init; } = new Dictionary<ModelKind, ModelRef>();

    /// <summary>By connection name.</summary>
    public IReadOnlyDictionary<string, ConnectionRateLimit> RateLimits { get; init; } = new Dictionary<string, ConnectionRateLimit>();

    /// <summary>The tenant's own cap.</summary>
    public TenantQuotas? Quotas { get; init; }

    /// <summary>The tenant's consent to content in telemetry. Takes effect only with the deployment's switch.</summary>
    public bool CaptureContent { get; init; }

    /// <summary>The retention of the tenant's usage records, within the deployment's bounds.</summary>
    public int? RetentionDays { get; init; }
}

/// <summary>A connection in a tenant's settings.</summary>
public sealed record TenantConnection
{
    /// <summary>Null: the entry gives the deployment's connection of this name the tenant's credential.</summary>
    public string? Provider { get; init; }

    /// <summary>Null: the provider's default endpoint.</summary>
    public Uri? Endpoint { get; init; }

    /// <summary>Settings of the provider's schema.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    /// <summary>A reference, never a value.</summary>
    public SecretReference? Credential { get; init; }

    /// <summary>On only when the deployment's <c>AllowTenantInsecureTransport</c> is on as well.</summary>
    public bool AllowInsecureTransport { get; init; }
}

/// <summary>A tenant's rate limit on a connection.</summary>
/// <param name="RequestsPerMinute">Requests a minute, or null for the deployment's.</param>
/// <param name="TokensPerMinute">Tokens a minute, or null for the deployment's.</param>
public sealed record ConnectionRateLimit(int? RequestsPerMinute, long? TokensPerMinute);

/// <summary>A tenant's quotas on tokens and cost, in a UTC day and month (design 04, section 9).</summary>
public sealed record TenantQuotas
{
    /// <summary>No limits.</summary>
    public static TenantQuotas None { get; } = new();

    /// <summary>Null: no limit from this source.</summary>
    public long? TokensPerDay { get; init; }

    /// <summary>Null: no limit from this source.</summary>
    public long? TokensPerMonth { get; init; }

    /// <summary>In the deployment's currency.</summary>
    public decimal? CostPerDay { get; init; }

    /// <summary>In the deployment's currency.</summary>
    public decimal? CostPerMonth { get; init; }

    /// <summary>The limit of one kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The limit, or null.</returns>
    public decimal? Get(QuotaKind kind) => kind switch
    {
        QuotaKind.TokensPerDay => TokensPerDay,
        QuotaKind.TokensPerMonth => TokensPerMonth,
        QuotaKind.CostPerDay => CostPerDay,
        QuotaKind.CostPerMonth => CostPerMonth,
        _ => null,
    };

    /// <summary>Whether any limit is set.</summary>
    public bool Any => TokensPerDay is not null || TokensPerMonth is not null || CostPerDay is not null || CostPerMonth is not null;
}
