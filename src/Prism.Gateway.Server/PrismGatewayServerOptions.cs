using System.Security.Claims;

namespace Prism.Gateway.Server;

/// <summary><c>Prism:Gateway:Server</c> (design 07, section 7).</summary>
public sealed class PrismGatewayServerOptions
{
    /// <summary>The section.</summary>
    public const string SectionName = "Prism:Gateway:Server";

    /// <summary>The largest request body, in bytes.</summary>
    public long MaxRequestBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>The most open streams for one caller.</summary>
    public int MaxConcurrentStreamsPerCaller { get; set; } = 32;

    /// <summary>Names a caller may use in the model field, each mapped to a model reference or <c>route:&lt;name&gt;</c>.</summary>
    public Dictionary<string, string> ModelAliases { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Whether the caller may name the feature with <c>X-Prism-Feature</c>. Otherwise it is <see cref="DefaultFeature"/>.</summary>
    public bool AllowFeatureHeader { get; set; } = true;

    /// <summary>The feature of a call that names none.</summary>
    public string DefaultFeature { get; set; } = "http";

    /// <summary>The longest deadline <c>X-Prism-Timeout-Ms</c> may set: the deployment's total timeout by default.</summary>
    public TimeSpan MaxTimeout { get; set; } = TimeSpan.FromSeconds(180);
}

/// <summary>The host's mapping from an authenticated caller to a tenant (GW-SRV-2). The tenant never comes from a header or the body. With no
/// registration every model route answers 401.</summary>
public interface ITenantFromPrincipal
{
    /// <summary>The caller's tenant, or null when the caller has none.</summary>
    /// <param name="caller">The authenticated caller.</param>
    /// <returns>The tenant, or null.</returns>
    string? GetTenant(ClaimsPrincipal caller);
}

/// <summary>Reads the tenant from a claim of the caller's credential, <c>prism_tenant</c> by default.</summary>
/// <param name="claimType">The claim that holds the tenant.</param>
public sealed class ClaimTenantFromPrincipal(string claimType = ClaimTenantFromPrincipal.DefaultClaim) : ITenantFromPrincipal
{
    /// <summary>The default claim.</summary>
    public const string DefaultClaim = "prism_tenant";

    /// <inheritdoc />
    public string? GetTenant(ClaimsPrincipal caller) =>
        caller?.Identity?.IsAuthenticated == true ? caller.FindFirst(claimType)?.Value : null;
}
