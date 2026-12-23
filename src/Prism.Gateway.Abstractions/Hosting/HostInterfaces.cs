using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Hosting;

/// <summary>The host's own source of connections, models, routes and defaults (GW-PRV-5). Trusted as the operator's configuration is.</summary>
public interface IConnectionSource
{
    /// <summary>A connection by name, or null.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="name">The connection's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The connection, or null.</returns>
    ValueTask<ConnectionDefinition?> FindConnectionAsync(string tenant, string name, CancellationToken ct);

    /// <summary>Every connection of the tenant that the source holds.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The connections.</returns>
    ValueTask<IReadOnlyList<ConnectionDefinition>> ListConnectionsAsync(string tenant, CancellationToken ct);

    /// <summary>The models of a connection that the source describes.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Descriptors.</returns>
    ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct);

    /// <summary>A route by name, or null.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="name">The route's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The models of the route, or null.</returns>
    ValueTask<IReadOnlyList<ModelRef>?> FindRouteAsync(string tenant, string name, CancellationToken ct);

    /// <summary>The default model of a kind, or null.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The model, or null.</returns>
    ValueTask<ModelRef?> FindDefaultAsync(string tenant, ModelKind kind, CancellationToken ct);
}

/// <summary>Credentials come from the host's secret provider (GW-SEC-1).</summary>
public interface ISecretProvider
{
    /// <summary>Fetches a secret. A tenant's reference resolves in the tenant's own scope and nowhere else.</summary>
    /// <param name="reference">The reference.</param>
    /// <param name="tenant">Null for a reference in the deployment's configuration.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The value.</returns>
    ValueTask<SecretValue> GetAsync(SecretReference reference, string? tenant, CancellationToken ct);
}

/// <summary>A reference to a secret. Never the value.</summary>
/// <param name="Name">The secret's name.</param>
public sealed record SecretReference(string Name);

/// <summary>A credential. It does not print its value, and every revealed value is registered with <see cref="SecretMasker"/>.</summary>
public sealed class SecretValue
{
    private readonly string _value;

    /// <summary>Creates a value.</summary>
    /// <param name="value">The secret.</param>
    /// <param name="version">The provider's version of it, where it reports one.</param>
    public SecretValue(string value, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        _value = value;
        Version = version;
    }

    /// <summary>The provider's version, used to keep a client whose credential did not change.</summary>
    public string? Version { get; }

    /// <summary>The value, for the place where a request is signed. Registers it with the masker.</summary>
    /// <returns>The value.</returns>
    public string Reveal()
    {
        SecretMasker.Register(_value);
        return _value;
    }

    /// <summary>Always a mask.</summary>
    /// <returns><c>***</c>.</returns>
    public override string ToString() => "***";
}

/// <summary>Masks every secret value that was revealed in this process (design 06, section 6).</summary>
public static class SecretMasker
{
    private const int MinimumLength = 6;
    private static readonly ConcurrentDictionary<string, byte> Values = new(StringComparer.Ordinal);

    /// <summary>Registers a value to be masked.</summary>
    /// <param name="value">The value.</param>
    public static void Register(string value)
    {
        if (value is { Length: >= MinimumLength })
        {
            Values.TryAdd(value, 0);
        }
    }

    /// <summary>Replaces every registered value in a text with <c>***</c>.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The masked text.</returns>
    public static string Mask(string? text)
    {
        if (string.IsNullOrEmpty(text) || Values.IsEmpty)
        {
            return text ?? string.Empty;
        }

        foreach (var value in Values.Keys)
        {
            if (text.Contains(value, StringComparison.Ordinal))
            {
                text = text.Replace(value, "***", StringComparison.Ordinal);
            }
        }

        return text;
    }
}

/// <summary>Guards endpoints that came from a tenant (GW-SEC-3, design 06, section 7).</summary>
public interface IEndpointGuard
{
    /// <summary>May this tenant name this endpoint? Asked when settings are written, and when a client is built.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The verdict.</returns>
    ValueTask<EndpointVerdict> CheckEndpointAsync(string tenant, Uri endpoint, CancellationToken ct);

    /// <summary>May the gateway connect to this resolved address for that endpoint? Asked when a connection is opened.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="address">The address the name resolved to.</param>
    /// <returns>The verdict.</returns>
    EndpointVerdict CheckAddress(string tenant, Uri endpoint, IPAddress address);
}

/// <summary>A guard's verdict.</summary>
/// <param name="Allowed">Whether it is allowed.</param>
/// <param name="Reason">Why not; safe to show, with no internal address.</param>
public readonly record struct EndpointVerdict(bool Allowed, string? Reason)
{
    /// <summary>Allowed.</summary>
    public static EndpointVerdict Allow { get; } = new(true, null);

    /// <summary>Refused.</summary>
    /// <param name="reason">Why.</param>
    /// <returns>The verdict.</returns>
    public static EndpointVerdict Deny(string reason) => new(false, reason);
}

/// <summary>Redacts text (GW-SEC-6). None is registered by default.</summary>
public interface IRedactor
{
    /// <summary>Redacts a text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="context">The purpose and the tenant.</param>
    /// <returns>The redacted text.</returns>
    string Redact(string text, RedactionContext context);
}

/// <summary>Why text is redacted, and for whom.</summary>
/// <param name="Purpose">The purpose.</param>
/// <param name="Tenant">The tenant.</param>
public sealed record RedactionContext(RedactionPurpose Purpose, string? Tenant);

/// <summary>The purpose of a redaction.</summary>
public enum RedactionPurpose
{
    /// <summary>Outbound text of a model call.</summary>
    ModelCall,

    /// <summary>Content captured in telemetry.</summary>
    Telemetry,
}

/// <summary>The host's decision on management operations (GW-SEC-7). The default grants nothing.</summary>
public interface IGatewayAuthorizer
{
    /// <summary>May this caller do this, for this tenant, on this resource?</summary>
    /// <param name="caller">The authenticated caller.</param>
    /// <param name="tenant">Null for an operation that spans tenants.</param>
    /// <param name="permission">A constant of <c>GatewayPermissions</c>.</param>
    /// <param name="resource">What the permission is asked for.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Whether it is granted.</returns>
    ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct);
}

/// <summary>What a permission is asked for.</summary>
/// <param name="Kind">One of settings, quotas, connection, usage, tenant.</param>
/// <param name="Id">Its identifier.</param>
public sealed record GatewayResource(string Kind, string Id);

/// <summary>The interface through which the gateway writes to the deployment's audit trail (GW-SEC-8).</summary>
public interface IGatewayAuditSink
{
    /// <summary>Writes one record.</summary>
    /// <param name="record">The record. It holds no credential and no content.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask WriteAsync(GatewayAuditRecord record, CancellationToken ct);
}

/// <summary>An audit record in the shape of the suite contract.</summary>
public sealed record GatewayAuditRecord
{
    /// <summary><c>$system</c> for what belongs to no tenant.</summary>
    public required string Tenant { get; init; }

    /// <summary>In UTC.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>user, service or system.</summary>
    public required string ActorKind { get; init; }

    /// <summary>The actor.</summary>
    public required string ActorId { get; init; }

    /// <summary>The action, such as <c>settings.change</c>.</summary>
    public required string Action { get; init; }

    /// <summary>What the action concerns.</summary>
    public required string TargetKind { get; init; }

    /// <summary>Its identifier.</summary>
    public required string TargetId { get; init; }

    /// <summary>success, failure or denied.</summary>
    public required string Outcome { get; init; }

    /// <summary>The run, where there is one.</summary>
    public string? RunId { get; init; }

    /// <summary>The trace.</summary>
    public string? TraceId { get; init; }

    /// <summary>Identifiers, counts, versions and field names. Never a value of a setting.</summary>
    public IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>();
}

/// <summary>Receives every usage record in batches (GW-USE-8). Best effort, at most once.</summary>
public interface IUsageSink
{
    /// <summary>Names the sink in metrics and logs.</summary>
    string Name { get; }

    /// <summary>Writes a batch.</summary>
    /// <param name="batch">The records.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask WriteAsync(IReadOnlyList<UsageRecord> batch, CancellationToken ct);
}
