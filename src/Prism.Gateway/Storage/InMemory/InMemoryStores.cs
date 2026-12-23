using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Storage.InMemory;

/// <summary>The data of the in-memory stores, keyed by tenant first. The ledger and the quota store work on the same counters.</summary>
public sealed class InMemoryGatewayData
{
    internal ConcurrentDictionary<string, TenantData> Tenants { get; } = new(StringComparer.Ordinal);

    internal TenantData For(string tenant)
    {
        GatewayTenants.Validate(tenant);
        return Tenants.GetOrAdd(tenant, _ => new TenantData());
    }

    internal TenantData? Find(string tenant)
    {
        GatewayTenants.Validate(tenant);
        return Tenants.GetValueOrDefault(tenant);
    }

    internal sealed class TenantData
    {
        public Lock Gate { get; } = new();
        public List<UsageRecord> Records { get; } = [];
        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
        public Dictionary<(QuotaKind Kind, DateOnly Period), Counter> Counters { get; } = [];
        public TenantQuotas? Limits { get; set; }
        public List<TenantSettingsVersion> Settings { get; } = [];
    }

    internal sealed class Counter
    {
        public decimal Used { get; set; }
        public DateTimeOffset? WarnedAt { get; set; }
    }
}

/// <summary>The in-memory ledger: idempotent by record id, counters moved with the records, bounded per tenant (design 05, section 7).</summary>
public sealed class InMemoryUsageLedger : IUsageLedger, ITenantDirectory
{
    private readonly InMemoryGatewayData _data;
    private readonly int _maxRecords;

    /// <summary>Creates the ledger.</summary>
    /// <param name="data">The shared data.</param>
    /// <param name="options">The gateway's options, for the bound of records per tenant.</param>
    public InMemoryUsageLedger(InMemoryGatewayData data, IOptions<PrismGatewayOptions> options)
    {
        _data = data;
        _maxRecords = options?.Value.Stores.InMemory.MaxRecordsPerTenant ?? 100_000;
    }

    /// <inheritdoc />
    public ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);
        ct.ThrowIfCancellationRequested();
        var data = _data.For(tenant);
        if (records.Any(r => !string.Equals(r.Tenant, tenant, StringComparison.Ordinal)))
        {
            throw new ArgumentException("Every record of an append names the tenant of the append.", nameof(records));
        }

        int appended = 0, present = 0;
        lock (data.Gate)
        {
            foreach (var record in records)
            {
                if (!data.Ids.Add(record.Id))
                {
                    present++;
                    continue;
                }

                Insert(data.Records, record);
                appended++;
                foreach (var kind in Enum.GetValues<QuotaKind>())
                {
                    var key = (kind, UsageAggregation.PeriodStart(kind, record.OccurredAt));
                    if (!data.Counters.TryGetValue(key, out var counter))
                    {
                        data.Counters[key] = counter = new InMemoryGatewayData.Counter();
                    }

                    counter.Used += UsageAggregation.Amount(kind, record);
                }
            }

            var excess = data.Records.Count - _maxRecords;
            if (excess > 0)
            {
                // The oldest are evicted: the list is kept in time order, so they are at its head. Their amounts stay in the counters and leave the
                // sums. Their ids go too, so that a process that runs for months holds a bounded set; only a record older than every kept one could be
                // counted twice, and the recorder never appends one again.
                foreach (var evicted in data.Records.Take(excess))
                {
                    data.Ids.Remove(evicted.Id);
                }

                data.Records.RemoveRange(0, excess);
            }
        }

        return ValueTask.FromResult(new AppendResult(appended, present));
    }

    /// <summary>Inserts in time order: an append at the end for a record no older than the last, which is nearly every one; else after the last of its time.</summary>
    private static void Insert(List<UsageRecord> records, UsageRecord record)
    {
        if (records.Count == 0 || records[^1].OccurredAt <= record.OccurredAt)
        {
            records.Add(record);
            return;
        }

        int low = 0, high = records.Count;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (records[middle].OccurredAt <= record.OccurredAt)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        records.Insert(low, record);
    }

    /// <inheritdoc />
    public ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct)
    {
        UsageAggregation.Validate(query);
        ct.ThrowIfCancellationRequested();
        var data = _data.Find(tenant);
        if (data is null)
        {
            return ValueTask.FromResult(new UsagePage([], null));
        }

        List<UsageRecord> page;
        lock (data.Gate)
        {
            IEnumerable<UsageRecord> matching = data.Records.Where(query.Filter.Matches);
            if (query.Cursor is not null)
            {
                var cursor = UsageAggregation.ReadCursor(query.Cursor);
                matching = matching.Where(r => UsageAggregation.IsAfter(r, cursor));
            }

            page = matching.OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.Id, StringComparer.Ordinal).Take(query.PageSize + 1).ToList();
        }

        var next = page.Count > query.PageSize ? UsageAggregation.Cursor(page[query.PageSize - 1]) : null;
        return ValueTask.FromResult(new UsagePage(page.Take(query.PageSize).ToList(), next));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageSum>> SumAsync(string tenant, UsageSumQuery query, CancellationToken ct)
    {
        UsageAggregation.Validate(query, acrossTenants: false);
        ct.ThrowIfCancellationRequested();
        var data = _data.Find(tenant);
        if (data is null)
        {
            return ValueTask.FromResult<IReadOnlyList<UsageSum>>([]);
        }

        lock (data.Gate)
        {
            return ValueTask.FromResult(UsageAggregation.Sum(data.Records.Where(query.Filter.Matches).ToList(), query.GroupBy));
        }
    }

    /// <inheritdoc />
    public ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.IsEmpty)
        {
            throw new ArgumentException("Set at least one of UserId, SessionId and RunId.", nameof(filter));
        }

        ct.ThrowIfCancellationRequested();
        var data = _data.Find(tenant);
        if (data is null)
        {
            return ValueTask.FromResult(0L);
        }

        long changed = 0;
        lock (data.Gate)
        {
            for (var i = 0; i < data.Records.Count; i++)
            {
                var record = data.Records[i];
                if (filter.Matches(record))
                {
                    data.Records[i] = record with
                    {
                        Tags = record.Tags with { UserId = null, SessionId = null, RunId = null, Extra = new Dictionary<string, string>() },
                        TraceId = null,
                    };
                    changed++;
                }
            }
        }

        return ValueTask.FromResult(changed);
    }

    /// <inheritdoc />
    public ValueTask<UsageRemoval> PurgeAsync(string tenant, DateTimeOffset recordsBefore, DateOnly dailyBefore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = _data.Find(tenant);
        if (data is null)
        {
            return ValueTask.FromResult(default(UsageRemoval));
        }

        lock (data.Gate)
        {
            var records = data.Records.RemoveAll(r => r.OccurredAt < recordsBefore);
            var cutoff = DateOnly.FromDateTime(recordsBefore.UtcDateTime);
            var ended = data.Counters.Keys.Where(k => PeriodEnd(k.Kind, k.Period) <= cutoff).ToList();
            foreach (var key in ended)
            {
                data.Counters.Remove(key);
            }

            return ValueTask.FromResult(new UsageRemoval(records, 0, ended.Count));
        }
    }

    /// <inheritdoc />
    public ValueTask<UsageRemoval> DeleteTenantAsync(string tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = _data.Find(tenant);
        if (data is null)
        {
            return ValueTask.FromResult(default(UsageRemoval));
        }

        lock (data.Gate)
        {
            var removal = new UsageRemoval(data.Records.Count, 0, data.Counters.Count);
            data.Records.Clear();
            data.Ids.Clear();
            data.Counters.Clear();
            return ValueTask.FromResult(removal);
        }
    }

    /// <inheritdoc />
    public async ValueTask ExportTenantAsync(string tenant, TenantExportWriter writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var data = _data.Find(tenant) ?? new InMemoryGatewayData.TenantData();
        List<UsageRecord> records;
        List<KeyValuePair<(QuotaKind Kind, DateOnly Period), InMemoryGatewayData.Counter>> counters;
        lock (data.Gate)
        {
            records = data.Records.OrderBy(r => r.OccurredAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
            counters = data.Counters.OrderBy(c => c.Key.Period).ThenBy(c => c.Key.Kind).ToList();
        }

        await TenantExportFormat.WriteNdjsonAsync(writer, "usage_records.ndjson", records.Select(TenantExportFormat.RecordRow), ct);
        var daily = UsageAggregation.Sum(records, [UsageDimension.Day, UsageDimension.Kind, UsageDimension.Connection, UsageDimension.Model, UsageDimension.Feature, UsageDimension.Outcome]);
        await TenantExportFormat.WriteNdjsonAsync(writer, "usage_daily.ndjson", daily.Select(s => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["tenant_id"] = tenant,
            ["day"] = s.Group[UsageDimension.Day],
            ["kind"] = s.Group[UsageDimension.Kind],
            ["connection"] = s.Group[UsageDimension.Connection],
            ["model"] = s.Group[UsageDimension.Model],
            ["feature"] = s.Group[UsageDimension.Feature],
            ["outcome"] = s.Group[UsageDimension.Outcome],
            ["currency"] = s.Currency ?? string.Empty,
            ["calls"] = s.Calls,
            ["attempts"] = s.Attempts,
            ["input_tokens"] = s.InputTokens,
            ["output_tokens"] = s.OutputTokens,
            ["cost"] = s.Cost?.ToString(CultureInfo.InvariantCulture),
        }), ct);
        await TenantExportFormat.WriteNdjsonAsync(writer, "quota_usage.ndjson", counters.Select(c => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["tenant_id"] = tenant,
            ["kind"] = WireNames.Quota(c.Key.Kind),
            ["period_start"] = c.Key.Period.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["used"] = c.Value.Used.ToString(CultureInfo.InvariantCulture),
            ["warned_at"] = c.Value.WarnedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        }), ct);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string>> ListTenantsAsync(CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<string>>(_data.Tenants.Keys.Order(StringComparer.Ordinal).ToList());

    internal static DateOnly PeriodEnd(QuotaKind kind, DateOnly start) =>
        kind is QuotaKind.TokensPerDay or QuotaKind.CostPerDay ? start.AddDays(1) : start.AddMonths(1);
}

/// <summary>The in-memory quota store.</summary>
public sealed class InMemoryQuotaStore(InMemoryGatewayData data) : IQuotaStore
{
    /// <inheritdoc />
    public ValueTask<TenantQuotas?> GetLimitsAsync(string tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenantData = data.Find(tenant);
        return ValueTask.FromResult(tenantData?.Limits is { Any: true } limits ? limits : null);
    }

    /// <inheritdoc />
    public ValueTask SetLimitsAsync(string tenant, TenantQuotas limits, string changedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ct.ThrowIfCancellationRequested();
        var tenantData = data.For(tenant);
        lock (tenantData.Gate)
        {
            tenantData.Limits = limits.Any ? limits : null;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<QuotaSnapshot> GetUsageAsync(string tenant, DateTimeOffset at, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenantData = data.Find(tenant);
        var counters = new List<QuotaCounter>(4);
        TenantQuotas limits = TenantQuotas.None;
        foreach (var kind in Enum.GetValues<QuotaKind>())
        {
            var period = UsageAggregation.PeriodStart(kind, at);
            InMemoryGatewayData.Counter? counter = null;
            if (tenantData is not null)
            {
                lock (tenantData.Gate)
                {
                    tenantData.Counters.TryGetValue((kind, period), out counter);
                    limits = tenantData.Limits ?? TenantQuotas.None;
                }
            }

            counters.Add(new QuotaCounter(kind, period, counter?.Used ?? 0m, counter?.WarnedAt));
        }

        return ValueTask.FromResult(new QuotaSnapshot(limits, counters, at));
    }

    /// <inheritdoc />
    public ValueTask<bool> MarkWarnedAsync(string tenant, QuotaKind kind, DateOnly periodStart, DateTimeOffset at, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenantData = data.For(tenant);
        lock (tenantData.Gate)
        {
            if (!tenantData.Counters.TryGetValue((kind, periodStart), out var counter))
            {
                tenantData.Counters[(kind, periodStart)] = counter = new InMemoryGatewayData.Counter();
            }

            if (counter.WarnedAt is not null)
            {
                return ValueTask.FromResult(false);
            }

            counter.WarnedAt = at;
            return ValueTask.FromResult(true);
        }
    }
}

/// <summary>The in-memory tenant settings store, with change notification in the process.</summary>
public sealed class InMemoryTenantSettingsStore(InMemoryGatewayData data, TimeProvider time) : ITenantSettingsStore, ITenantSettingsChanges
{
    private readonly List<Action<string>> _subscribers = [];
    private readonly Lock _subscribersGate = new();

    /// <inheritdoc />
    public ValueTask<TenantSettingsVersion?> GetAsync(string tenant, int? version, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenantData = data.Find(tenant);
        if (tenantData is null)
        {
            return ValueTask.FromResult<TenantSettingsVersion?>(null);
        }

        lock (tenantData.Gate)
        {
            var found = version is null ? tenantData.Settings.LastOrDefault() : tenantData.Settings.FirstOrDefault(v => v.Version == version);
            return ValueTask.FromResult(found);
        }
    }

    /// <inheritdoc />
    public ValueTask<TenantSettingsVersion> UpdateAsync(string tenant, TenantModelSettings settings, int expectedVersion, string changedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ct.ThrowIfCancellationRequested();
        var tenantData = data.For(tenant);
        TenantSettingsVersion written;
        lock (tenantData.Gate)
        {
            var current = tenantData.Settings.Count == 0 ? 0 : tenantData.Settings[^1].Version;
            if (current != expectedVersion)
            {
                throw new GatewayConfigurationException(
                    $"The settings of the tenant are at version {current}, not {expectedVersion}. Read them again and retry.", GatewayErrorCodes.SettingsVersionConflict);
            }

            written = new TenantSettingsVersion(tenant, current + 1, settings, changedBy, time.GetUtcNow());
            tenantData.Settings.Add(written);
        }

        Notify(tenant);
        return ValueTask.FromResult(written);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantSettingsVersionInfo>> ListVersionsAsync(string tenant, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenantData = data.Find(tenant);
        if (tenantData is null)
        {
            return ValueTask.FromResult<IReadOnlyList<TenantSettingsVersionInfo>>([]);
        }

        lock (tenantData.Gate)
        {
            return ValueTask.FromResult<IReadOnlyList<TenantSettingsVersionInfo>>(tenantData.Settings.AsEnumerable().Reverse().Take(limit)
                .Select(v => new TenantSettingsVersionInfo(v.Version, v.ChangedBy, v.ChangedAt)).ToList());
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteAsync(string tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenantData = data.Find(tenant);
        if (tenantData is null)
        {
            return ValueTask.FromResult(0);
        }

        int count;
        lock (tenantData.Gate)
        {
            count = tenantData.Settings.Count;
            tenantData.Settings.Clear();
        }

        Notify(tenant);
        return ValueTask.FromResult(count);
    }

    /// <inheritdoc />
    public IDisposable Subscribe(Action<string> onTenantChanged)
    {
        lock (_subscribersGate)
        {
            _subscribers.Add(onTenantChanged);
        }

        return new Subscription(this, onTenantChanged);
    }

    private void Notify(string tenant)
    {
        Action<string>[] subscribers;
        lock (_subscribersGate)
        {
            subscribers = [.. _subscribers];
        }

        foreach (var subscriber in subscribers)
        {
            subscriber(tenant);
        }
    }

    private sealed class Subscription(InMemoryTenantSettingsStore store, Action<string> callback) : IDisposable
    {
        public void Dispose()
        {
            lock (store._subscribersGate)
            {
                store._subscribers.Remove(callback);
            }
        }
    }
}

/// <summary>The in-memory reader across tenants.</summary>
public sealed class InMemoryGatewayManagementReader(InMemoryGatewayData data) : IGatewayManagementReader
{
    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageSum>> SumAsync(GatewayManagementScope scope, UsageSumQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        UsageAggregation.Validate(query, acrossTenants: true);
        var records = new List<UsageRecord>();
        foreach (var tenantData in data.Tenants.Values)
        {
            lock (tenantData.Gate)
            {
                records.AddRange(tenantData.Records.Where(query.Filter.Matches));
            }
        }

        return ValueTask.FromResult(UsageAggregation.Sum(records, query.GroupBy));
    }
}
