using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Security;

/// <summary>The default secret provider over .NET configuration (design 06, section 6).
/// A deployment reference reads <c>Prism:Gateway:Secrets:&lt;name&gt;</c>; a tenant's reads <c>Prism:Gateway:Secrets:Tenants:&lt;tenant&gt;:&lt;name&gt;</c> and nowhere else.</summary>
public sealed class ConfigurationSecretProvider : ISecretProvider
{
    private readonly IConfiguration? _configuration;

    /// <summary>Creates the provider.</summary>
    /// <param name="configuration">The host's configuration; null when the host has none.</param>
    public ConfigurationSecretProvider(IConfiguration? configuration = null) => _configuration = configuration;

    /// <inheritdoc />
    public ValueTask<SecretValue> GetAsync(SecretReference reference, string? tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var key = tenant is null
            ? $"Prism:Gateway:Secrets:{reference.Name}"
            : $"Prism:Gateway:Secrets:Tenants:{tenant}:{reference.Name}";
        var value = tenant is null ? _configuration?[key] : TenantValue(tenant, reference.Name);
        if (string.IsNullOrEmpty(value))
        {
            throw new SecretNotFoundException(key);
        }

        var version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];
        return ValueTask.FromResult(new SecretValue(value, version));
    }

    // Configuration keys ignore case, and tenant identifiers do not (design 06, section 2): the tenant's section is matched exactly, so
    // tenant `ACME` cannot read the secrets configured for tenant `acme` (threat T4).
    private string? TenantValue(string tenant, string name)
    {
        var section = _configuration?.GetSection("Prism:Gateway:Secrets:Tenants").GetChildren()
            .FirstOrDefault(c => string.Equals(c.Key, tenant, StringComparison.Ordinal));
        return section?[name];
    }
}

/// <summary>A secret that the provider does not hold. The message names the key, never a value.</summary>
public sealed class SecretNotFoundException(string key)
    : Exception($"No secret is configured at `{key}`. Set it in configuration, an environment variable or a key vault, or name another secret.")
{
    /// <summary>The key that was read.</summary>
    public string Key { get; } = key;
}

/// <summary>The default guard: every endpoint that came from a tenant is refused (design 06, section 7).</summary>
public sealed class DenyTenantEndpointsGuard : IEndpointGuard
{
    private const string Reason = "no endpoint guard is registered, so endpoints supplied by a tenant are refused";

    /// <inheritdoc />
    public ValueTask<EndpointVerdict> CheckEndpointAsync(string tenant, Uri endpoint, CancellationToken ct) =>
        ValueTask.FromResult(EndpointVerdict.Deny(Reason));

    /// <inheritdoc />
    public EndpointVerdict CheckAddress(string tenant, Uri endpoint, IPAddress address) => EndpointVerdict.Deny(Reason);
}

/// <summary>The default authoriser: grants nothing (design 06, section 5).</summary>
public sealed class DenyAllAuthorizer : IGatewayAuthorizer
{
    /// <inheritdoc />
    public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
        ValueTask.FromResult(false);
}

/// <summary>Grants everything. Registered by <c>AuthorizeAllForDevelopment()</c>; the host refuses to start with it outside development.</summary>
public sealed class DevelopmentAuthorizer : IGatewayAuthorizer
{
    /// <inheritdoc />
    public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
        ValueTask.FromResult(true);
}
