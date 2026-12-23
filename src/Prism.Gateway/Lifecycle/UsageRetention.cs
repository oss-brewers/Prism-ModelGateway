using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Storage;
using Prism.Gateway.Tenancy;

namespace Prism.Gateway.Lifecycle;

/// <summary>The result of one retention run.</summary>
/// <param name="Tenants">Tenants purged.</param>
/// <param name="Removed">What was removed, summed.</param>
public sealed record RetentionRun(int Tenants, UsageRemoval Removed);

/// <summary>Purges usage past its retention (GW-USE-9, design 04, section 11): the deployment's <c>RetentionMonths</c>, or a tenant's shorter
/// <c>RetentionDays</c>, and daily rows past <c>DailyRetentionMonths</c>. Safe to run at any time and to run twice.</summary>
public sealed class UsageRetention
{
    private readonly IUsageLedger _ledger;
    private readonly ITenantDirectory? _directory;
    private readonly IOptionsMonitor<PrismGatewayOptions> _options;
    private readonly TimeProvider _time;
    private readonly Func<string, CancellationToken, ValueTask<int?>> _tenantRetentionDays;

    internal UsageRetention(IUsageLedger ledger, IOptionsMonitor<PrismGatewayOptions> options, TimeProvider time, TenantSettingsProvider settings, ITenantDirectory? directory = null)
    {
        _ledger = ledger;
        _directory = directory;
        _options = options;
        _time = time;
        _tenantRetentionDays = async (tenant, ct) => (await settings.GetAsync(tenant, ct)).Settings.RetentionDays;
    }

    /// <summary>The cut-offs for a tenant: records before the first value and daily rows before the second are removed.</summary>
    /// <param name="tenantRetentionDays">The tenant's own period, already narrowed.</param>
    /// <returns>The cut-offs.</returns>
    public (DateTimeOffset RecordsBefore, DateOnly DailyBefore) CutOffs(int? tenantRetentionDays)
    {
        var usage = _options.CurrentValue.Usage;
        var now = _time.GetUtcNow();
        var records = now.AddMonths(-usage.RetentionMonths);
        if (tenantRetentionDays is { } days)
        {
            var tenantCut = now.AddDays(-Math.Clamp(days, usage.MinRetentionDays, usage.RetentionMonths * 31));
            if (tenantCut > records)
            {
                records = tenantCut; // a tenant's period can only be shorter
            }
        }

        return (records, DateOnly.FromDateTime(now.AddMonths(-usage.DailyRetentionMonths).UtcDateTime));
    }

    /// <summary>Purges one tenant.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the purge; a purge that is interrupted is run again.</param>
    /// <returns>What was removed.</returns>
    public async ValueTask<UsageRemoval> PurgeTenantAsync(string tenant, CancellationToken ct)
    {
        var (records, daily) = CutOffs(await _tenantRetentionDays(tenant, ct));
        return await _ledger.PurgeAsync(tenant, records, daily, ct);
    }

    /// <summary>Purges every tenant that the store lists.</summary>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>The run's result.</returns>
    public async ValueTask<RetentionRun> RunOnceAsync(CancellationToken ct)
    {
        var tenants = _directory is null ? [] : await _directory.ListTenantsAsync(ct);
        long records = 0, daily = 0, counters = 0;
        foreach (var tenant in tenants)
        {
            var removed = await PurgeTenantAsync(tenant, ct);
            records += removed.Records;
            daily += removed.DailyRows;
            counters += removed.Counters;
        }

        return new RetentionRun(tenants.Count, new UsageRemoval(records, daily, counters));
    }
}
