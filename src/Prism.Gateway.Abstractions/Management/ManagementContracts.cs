using System.Security.Claims;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Management;

/// <summary>Reads usage, after checking the caller's permission (design 04, section 7).</summary>
public interface IUsageReader
{
    /// <summary>Records of a tenant. Needs <c>gateway.usage.read</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>A page.</returns>
    ValueTask<UsagePage> QueryAsync(ClaimsPrincipal caller, string tenant, UsageQuery query, CancellationToken ct);

    /// <summary>Sums of a tenant. Needs <c>gateway.usage.read</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Sums.</returns>
    ValueTask<IReadOnlyList<UsageSum>> SumAsync(ClaimsPrincipal caller, string tenant, UsageSumQuery query, CancellationToken ct);

    /// <summary>Sums across tenants. Needs <c>gateway.usage.read_all_tenants</c>, and is audited.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Sums.</returns>
    ValueTask<IReadOnlyList<UsageSum>> SumAllTenantsAsync(ClaimsPrincipal caller, UsageSumQuery query, CancellationToken ct);
}

/// <summary>The management operations on a tenant (design 06, section 4). Every member takes the caller and is authorised first.</summary>
public interface IGatewayAdministration
{
    /// <summary>The current settings. Needs <c>gateway.settings.read</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The settings, or null when the tenant has none.</returns>
    ValueTask<TenantSettingsVersion?> GetSettingsAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct);

    /// <summary>Writes new settings, through the validator and the narrowing rule. Needs <c>gateway.settings.write</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="expectedVersion">The version replaced; 0 for none.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The new version.</returns>
    ValueTask<TenantSettingsVersion> UpdateSettingsAsync(ClaimsPrincipal caller, string tenant, TenantModelSettings settings, int expectedVersion, CancellationToken ct);

    /// <summary>Limits and counters. Needs <c>gateway.settings.read</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The snapshot.</returns>
    ValueTask<QuotaSnapshot> GetQuotasAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct);

    /// <summary>Replaces the operator's assignment. Needs <c>gateway.settings.write</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="quotas">The limits.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask UpdateQuotasAsync(ClaimsPrincipal caller, string tenant, TenantQuotas quotas, CancellationToken ct);

    /// <summary>Checks a connection as the tenant. Needs <c>gateway.connections.check</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The result.</returns>
    ValueTask<ConnectionCheck> CheckConnectionAsync(ClaimsPrincipal caller, string tenant, string connection, CancellationToken ct);

    /// <summary>Removes all that the gateway holds for the tenant. Needs <c>gateway.tenants.delete</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What was removed.</returns>
    ValueTask<TenantDeletion> DeleteTenantAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct);

    /// <summary>Writes one archive of the tenant's data. Needs <c>gateway.tenants.export</c>.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="destination">The stream that receives the ZIP archive.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask ExportTenantAsync(ClaimsPrincipal caller, string tenant, Stream destination, CancellationToken ct);
}

/// <summary>What a tenant's deletion removed.</summary>
/// <param name="SettingsVersions">Versions of the settings.</param>
/// <param name="Usage">Records, daily rows and counters.</param>
public sealed record TenantDeletion(int SettingsVersions, UsageRemoval Usage);

/// <summary>The seven permissions of design 06, section 5.</summary>
public static class GatewayPermissions
{
    /// <summary>Read a tenant's settings, limits and counters.</summary>
    public const string SettingsRead = "gateway.settings.read";

    /// <summary>Change a tenant's settings and quotas.</summary>
    public const string SettingsWrite = "gateway.settings.write";

    /// <summary>Read a tenant's usage.</summary>
    public const string UsageRead = "gateway.usage.read";

    /// <summary>Read sums across tenants.</summary>
    public const string UsageReadAllTenants = "gateway.usage.read_all_tenants";

    /// <summary>Check a connection.</summary>
    public const string ConnectionsCheck = "gateway.connections.check";

    /// <summary>Delete all that the gateway holds for a tenant.</summary>
    public const string TenantsDelete = "gateway.tenants.delete";

    /// <summary>Export it.</summary>
    public const string TenantsExport = "gateway.tenants.export";

    /// <summary>Every permission.</summary>
    public static IReadOnlyList<string> All { get; } =
        [SettingsRead, SettingsWrite, UsageRead, UsageReadAllTenants, ConnectionsCheck, TenantsDelete, TenantsExport];
}

/// <summary>The audit actions of design 06, section 10.</summary>
public static class GatewayAuditActions
{
    /// <summary>A tenant's settings changed.</summary>
    public const string SettingsChange = "settings.change";

    /// <summary>A tenant's quotas changed.</summary>
    public const string QuotaChange = "quota.change";

    /// <summary>A new price table took effect.</summary>
    public const string PricesChange = "prices.change";

    /// <summary>A connection was checked.</summary>
    public const string ConnectionCheck = "connection.check";

    /// <summary>A tenant was deleted.</summary>
    public const string TenantDelete = "tenant.delete";

    /// <summary>A tenant was exported.</summary>
    public const string TenantExport = "tenant.export";

    /// <summary>Usage was read across tenants.</summary>
    public const string UsageReadAllTenants = "usage.read_all_tenants";

    /// <summary>An authorisation was refused.</summary>
    public const string AuthorizationRefused = "authorization.refused";

    /// <summary>A tenant's endpoint was blocked.</summary>
    public const string EndpointBlocked = "endpoint.blocked";

    /// <summary>Every action.</summary>
    public static IReadOnlyList<string> All { get; } =
        [SettingsChange, QuotaChange, PricesChange, ConnectionCheck, TenantDelete, TenantExport, UsageReadAllTenants, AuthorizationRefused, EndpointBlocked];
}
