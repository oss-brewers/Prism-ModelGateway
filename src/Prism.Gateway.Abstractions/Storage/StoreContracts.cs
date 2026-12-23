using Prism.Gateway.Usage;

namespace Prism.Gateway.Storage;

/// <summary>The ledger of usage records, with the quota counters (design 05, section 3). Every member takes the tenant.</summary>
public interface IUsageLedger
{
    /// <summary>Writes the records of one tenant and adds their amounts to that tenant's quota counters, in one transaction.
    /// A record whose id the ledger already holds is skipped, and is not counted again.</summary>
    /// <param name="tenant">The tenant. Every record must name it.</param>
    /// <param name="records">The records.</param>
    /// <param name="ct">Cancels the append.</param>
    /// <returns>How many were appended and how many were already present.</returns>
    ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct);

    /// <summary>Keyset pages, newest first.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>A page.</returns>
    ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct);

    /// <summary>Sums, grouped.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>One sum for each group.</returns>
    ValueTask<IReadOnlyList<UsageSum>> SumAsync(string tenant, UsageSumQuery query, CancellationToken ct);

    /// <summary>Forgetting: clears the user, session, run, extra tags and trace of matching records. Amounts are unchanged.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="filter">Which records.</param>
    /// <param name="ct">Cancels the change.</param>
    /// <returns>The records changed.</returns>
    ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct);

    /// <summary>Removes records before a time, daily rows before a day, and counters of periods that ended before the records' cut-off.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="recordsBefore">The records' cut-off.</param>
    /// <param name="dailyBefore">The daily rows' cut-off.</param>
    /// <param name="ct">Cancels the purge.</param>
    /// <returns>What was removed.</returns>
    ValueTask<UsageRemoval> PurgeAsync(string tenant, DateTimeOffset recordsBefore, DateOnly dailyBefore, CancellationToken ct);

    /// <summary>Removes the tenant's records, roll-up rows and counters.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the deletion.</param>
    /// <returns>What was removed.</returns>
    ValueTask<UsageRemoval> DeleteTenantAsync(string tenant, CancellationToken ct);

    /// <summary>Writes one file for each table the ledger owns.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="writer">Where the files go.</param>
    /// <param name="ct">Cancels the export.</param>
    /// <returns>A task.</returns>
    ValueTask ExportTenantAsync(string tenant, TenantExportWriter writer, CancellationToken ct);
}

/// <summary>The result of an append.</summary>
/// <param name="Appended">Records inserted.</param>
/// <param name="AlreadyPresent">Records skipped because the ledger held their id.</param>
public readonly record struct AppendResult(int Appended, int AlreadyPresent);

/// <summary>What a purge or a deletion removed.</summary>
/// <param name="Records">Usage records.</param>
/// <param name="DailyRows">Roll-up rows.</param>
/// <param name="Counters">Quota counters.</param>
public readonly record struct UsageRemoval(long Records, long DailyRows, long Counters);

/// <summary>A tenant's assigned limits and counters.</summary>
public interface IQuotaStore
{
    /// <summary>The operator's assignment, or null when nothing is assigned.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The limits, or null.</returns>
    ValueTask<TenantQuotas?> GetLimitsAsync(string tenant, CancellationToken ct);

    /// <summary>Replaces the assignment. <see cref="TenantQuotas.None"/> removes it.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="limits">The limits.</param>
    /// <param name="changedBy">Who changed them.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask SetLimitsAsync(string tenant, TenantQuotas limits, string changedBy, CancellationToken ct);

    /// <summary>The assigned limits and the four counters of the day and the month that hold <paramref name="at"/>, in one round trip.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="at">The instant.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The snapshot.</returns>
    ValueTask<QuotaSnapshot> GetUsageAsync(string tenant, DateTimeOffset at, CancellationToken ct);

    /// <summary>Sets the warning mark of a counter where none is set.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="kind">The quota.</param>
    /// <param name="periodStart">The start of the period.</param>
    /// <param name="at">When.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>True for the one caller that set it.</returns>
    ValueTask<bool> MarkWarnedAsync(string tenant, QuotaKind kind, DateOnly periodStart, DateTimeOffset at, CancellationToken ct);
}

/// <summary>A tenant's limits and counters at an instant.</summary>
/// <param name="Limits">The operator's assignment, or <see cref="TenantQuotas.None"/>.</param>
/// <param name="Counters">The four counters.</param>
/// <param name="ReadAt">When they were read.</param>
public sealed record QuotaSnapshot(TenantQuotas Limits, IReadOnlyList<QuotaCounter> Counters, DateTimeOffset ReadAt)
{
    /// <summary>The use of one kind, or 0.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The use.</returns>
    public decimal Used(QuotaKind kind) => Counters.FirstOrDefault(c => c.Kind == kind)?.Used ?? 0m;
}

/// <summary>One counter.</summary>
/// <param name="Kind">The quota.</param>
/// <param name="PeriodStart">The start of its period, in UTC.</param>
/// <param name="Used">Tokens or cost.</param>
/// <param name="WarnedAt">When the warning mark was set.</param>
public sealed record QuotaCounter(QuotaKind Kind, DateOnly PeriodStart, decimal Used, DateTimeOffset? WarnedAt);

/// <summary>Versioned tenant settings.</summary>
public interface ITenantSettingsStore
{
    /// <summary>A version, or the current one when <paramref name="version"/> is null.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The version, or null.</returns>
    ValueTask<TenantSettingsVersion?> GetAsync(string tenant, int? version, CancellationToken ct);

    /// <summary>Writes version <paramref name="expectedVersion"/> + 1. Refused when the current version is not
    /// <paramref name="expectedVersion"/>; 0 means no settings yet.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="settings">The settings, as written.</param>
    /// <param name="expectedVersion">The version replaced.</param>
    /// <param name="changedBy">Who changed them.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>The new version.</returns>
    /// <exception cref="GatewayConfigurationException">With the code <c>settings.version_conflict</c> for a stale version.</exception>
    ValueTask<TenantSettingsVersion> UpdateAsync(string tenant, TenantModelSettings settings, int expectedVersion, string changedBy, CancellationToken ct);

    /// <summary>Versions, newest first.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="limit">At most this many.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The versions.</returns>
    ValueTask<IReadOnlyList<TenantSettingsVersionInfo>> ListVersionsAsync(string tenant, int limit, CancellationToken ct);

    /// <summary>Deletes every version.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the deletion.</param>
    /// <returns>How many versions were deleted.</returns>
    ValueTask<int> DeleteAsync(string tenant, CancellationToken ct);
}

/// <summary>One version of a tenant's settings.</summary>
/// <param name="Tenant">The tenant.</param>
/// <param name="Version">From 1, with no gap.</param>
/// <param name="Settings">The settings, as written.</param>
/// <param name="ChangedBy">Who.</param>
/// <param name="ChangedAt">When.</param>
public sealed record TenantSettingsVersion(string Tenant, int Version, TenantModelSettings Settings, string ChangedBy, DateTimeOffset ChangedAt);

/// <summary>A version, without its settings.</summary>
/// <param name="Version">The version.</param>
/// <param name="ChangedBy">Who.</param>
/// <param name="ChangedAt">When.</param>
public sealed record TenantSettingsVersionInfo(int Version, string ChangedBy, DateTimeOffset ChangedAt);

/// <summary>Tells a process that a tenant's settings changed in any process (GW-TEN-7).</summary>
public interface ITenantSettingsChanges
{
    /// <summary>Subscribes to changes.</summary>
    /// <param name="onTenantChanged">Called with the tenant.</param>
    /// <returns>Ends the subscription.</returns>
    IDisposable Subscribe(Action<string> onTenantChanged);
}

/// <summary>The only interface that reads across tenants (GW-TEN-8).</summary>
public interface IGatewayManagementReader
{
    /// <summary>Sums across tenants.</summary>
    /// <param name="scope">The scope the authorisation service made.</param>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Sums.</returns>
    ValueTask<IReadOnlyList<UsageSum>> SumAsync(GatewayManagementScope scope, UsageSumQuery query, CancellationToken ct);
}

/// <summary>A scope that reads across tenants. Only the authorisation service makes one, after the permission check and the audit record.</summary>
public sealed class GatewayManagementScope
{
    internal GatewayManagementScope(string actor) => Actor = actor;

    /// <summary>Who the scope was made for.</summary>
    public string Actor { get; }
}

/// <summary>Where an export's files go (design 05, section 8).</summary>
public abstract class TenantExportWriter
{
    /// <summary>Opens a file of the archive.</summary>
    /// <param name="name">The file's name, such as <c>usage_records.ndjson</c>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A stream the caller writes and disposes.</returns>
    public abstract ValueTask<Stream> OpenFileAsync(string name, CancellationToken ct);
}

/// <summary>Optional, beside the stores: lists the tenants that hold data, for retention and roll-ups that work tenant by tenant.</summary>
public interface ITenantDirectory
{
    /// <summary>The tenants that hold any data in the store.</summary>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Tenant identifiers.</returns>
    ValueTask<IReadOnlyList<string>> ListTenantsAsync(CancellationToken ct);
}

/// <summary>Optional, beside the stores: the store's own view of its health, such as the partitions that remain (design 07, section 6).</summary>
public interface IStoreHealthProbe
{
    /// <summary>Checks the store with a bounded query.</summary>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>The status and a stable description with no connection string or credential.</returns>
    ValueTask<StoreHealth> CheckAsync(CancellationToken ct);
}

/// <summary>A store's health.</summary>
/// <param name="Status">The status.</param>
/// <param name="Description">A stable description.</param>
public sealed record StoreHealth(StoreHealthStatus Status, string Description);

/// <summary>The status of a store.</summary>
public enum StoreHealthStatus
{
    /// <summary>The store answers and its schema is supported.</summary>
    Healthy,

    /// <summary>The store answers with a problem that needs attention.</summary>
    Degraded,

    /// <summary>The store cannot be used.</summary>
    Unhealthy,
}
