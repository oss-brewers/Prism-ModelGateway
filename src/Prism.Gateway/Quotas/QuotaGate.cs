using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Quotas;

/// <summary>Effective limits: for each kind, the operator's assignment or the default, and then the lower of that and the tenant's own cap
/// (design 04, section 9.1).</summary>
internal static class EffectiveQuotas
{
    public static TenantQuotas Combine(TenantQuotas? assignment, TenantQuotas defaults, TenantQuotas? tenantCap)
    {
        decimal? Pick(QuotaKind kind)
        {
            var given = assignment?.Get(kind) ?? defaults.Get(kind);
            var cap = tenantCap?.Get(kind);
            return given is null ? cap : cap is null ? given : Math.Min(given.Value, cap.Value);
        }

        return new TenantQuotas
        {
            TokensPerDay = ToLong(Pick(QuotaKind.TokensPerDay)),
            TokensPerMonth = ToLong(Pick(QuotaKind.TokensPerMonth)),
            CostPerDay = Pick(QuotaKind.CostPerDay),
            CostPerMonth = Pick(QuotaKind.CostPerMonth),
        };
    }

    /// <summary>The limits in force before a tenant's cap: the assignment, or the default where none is assigned.</summary>
    public static TenantQuotas InForce(TenantQuotas? assignment, TenantQuotas defaults) => Combine(assignment, defaults, null);

    private static long? ToLong(decimal? value) => value is null ? null : (long)Math.Floor(value.Value);
}

/// <summary>A tenant's counters, no older than <c>MaxStaleness</c>. One read runs for a tenant at a time; an entry older than half the bound
/// is refreshed in the background. A read that fails or times out refuses the call (GW-SEC-9).</summary>
internal sealed class QuotaCounterCache(
    IOptionsMonitor<PrismGatewayOptions> options,
    TimeProvider time,
    IUsageRecorder recorder,
    QuotaWarnings warnings,
    IQuotaStore? store = null)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async ValueTask<QuotaSnapshot> GetAsync(string tenant, CancellationToken ct)
    {
        var quotas = options.CurrentValue.Quotas;
        var now = time.GetUtcNow();
        var entry = _entries.GetOrAdd(tenant, _ => new Entry());
        var snapshot = entry.Snapshot;
        var fresh = snapshot is not null && now - snapshot.ReadAt < quotas.MaxStaleness
            && DateOnly.FromDateTime(snapshot.ReadAt.UtcDateTime) == DateOnly.FromDateTime(now.UtcDateTime);
        if (fresh)
        {
            if (now - snapshot!.ReadAt >= quotas.MaxStaleness / 2)
            {
                _ = RefreshAsync(tenant, entry, CancellationToken.None).AsTask().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }

            return snapshot;
        }

        return await RefreshAsync(tenant, entry, ct);
    }

    public void Invalidate(string tenant) => _entries.TryRemove(tenant, out _);

    private ValueTask<QuotaSnapshot> RefreshAsync(string tenant, Entry entry, CancellationToken ct)
    {
        Task<QuotaSnapshot> read;
        lock (entry)
        {
            // A read that completed synchronously has already cleared the field in its finally, so a completed task is never reused.
            if (entry.Reading is null || entry.Reading.IsCompleted)
            {
                entry.Reading = ReadAsync(tenant, entry);
            }

            read = entry.Reading;
        }

        return new ValueTask<QuotaSnapshot>(read.WaitAsync(ct));
    }

    private async Task<QuotaSnapshot> ReadAsync(string tenant, Entry entry)
    {
        try
        {
            var quotas = options.CurrentValue.Quotas;
            var tracker = recorder as IPendingUsageTracker;
            var sequence = tracker?.CommitSequence ?? 0;
            using var timeout = new CancellationTokenSource(quotas.ReadTimeout, time);
            QuotaSnapshot snapshot;
            try
            {
                snapshot = await store!.GetUsageAsync(tenant, time.GetUtcNow(), timeout.Token).AsTask().WaitAsync(quotas.ReadTimeout, time);
            }
            catch (Exception ex)
            {
                throw new GatewayUnavailableException("The tenant's quota counters could not be read in time. A retry can succeed.", ex);
            }

            tracker?.Acknowledge(tenant, sequence);
            entry.Snapshot = snapshot;
            warnings.Check(tenant, snapshot);
            return snapshot;
        }
        finally
        {
            lock (entry)
            {
                entry.Reading = null;
            }
        }
    }

    private sealed class Entry
    {
        public QuotaSnapshot? Snapshot { get; set; }
        public Task<QuotaSnapshot>? Reading { get; set; }
    }
}

/// <summary>Raises a warning once in a period when a tenant passes a share of a quota, once across instances (GW-QTA-3).</summary>
internal sealed class QuotaWarnings(
    IOptionsMonitor<PrismGatewayOptions> options,
    TimeProvider time,
    GatewayTelemetry telemetry,
    ILogger<QuotaWarnings> logger,
    TenantLimitsSource limits,
    IQuotaStore? store = null)
{
    public void Check(string tenant, QuotaSnapshot snapshot)
    {
        if (store is null)
        {
            return;
        }

        _ = CheckAsync(tenant, snapshot);
    }

    private async Task CheckAsync(string tenant, QuotaSnapshot snapshot)
    {
        try
        {
            var effective = await limits.GetAsync(tenant, snapshot, CancellationToken.None);
            var share = (decimal)options.CurrentValue.Quotas.WarningShare;
            foreach (var counter in snapshot.Counters)
            {
                if (counter.WarnedAt is not null || effective.Get(counter.Kind) is not { } limit || limit <= 0 || counter.Used < limit * share)
                {
                    continue;
                }

                if (await store!.MarkWarnedAsync(tenant, counter.Kind, counter.PeriodStart, time.GetUtcNow(), CancellationToken.None))
                {
                    telemetry.QuotaWarnings.Add(1, new KeyValuePair<string, object?>("prism.gateway.quota.kind", WireNames.Quota(counter.Kind)));
                    Log.QuotaWarning(logger, tenant, counter.Kind.ToString(), counter.Used, limit);
                }
            }
        }
        catch (Exception ex)
        {
            Log.QuotaWarningMarkFailed(logger, ex, tenant);
        }
    }
}

/// <summary>Works out a tenant's effective limits from a snapshot, the deployment's defaults and the tenant's settings.</summary>
internal sealed class TenantLimitsSource(IOptionsMonitor<PrismGatewayOptions> options, Tenancy.TenantSettingsProvider settings)
{
    public async ValueTask<TenantQuotas> GetAsync(string tenant, QuotaSnapshot snapshot, CancellationToken ct)
    {
        var effective = await settings.GetAsync(tenant, ct);
        return EffectiveQuotas.Combine(snapshot.Limits.Any ? snapshot.Limits : null, options.CurrentValue.Quotas.Defaults.ToQuotas(), effective.Settings.Quotas);
    }
}

/// <summary>Admission by quota, before any provider is called (GW-QTA-1, GW-QTA-2; design 04, section 9.2).</summary>
internal sealed class QuotaGate(
    IOptionsMonitor<PrismGatewayOptions> options,
    PrismGatewayBuilder builder,
    QuotaCounterCache counters,
    IUsageRecorder recorder,
    PriceTable prices,
    GatewayTelemetry telemetry,
    TimeProvider time,
    IQuotaStore? store = null)
{
    /// <summary>On when a store is registered and quotas are not switched off.</summary>
    public bool Enabled => store is not null && builder.StoreMode != GatewayStoreMode.None && options.CurrentValue.Quotas.Enabled != false;

    private int _tracking;

    public async ValueTask AdmitAsync(RequestScope scope, CancellationToken ct)
    {
        if (Volatile.Read(ref _tracking) == 0 && Interlocked.Exchange(ref _tracking, 1) == 0 && recorder is ChannelUsageRecorder channel)
        {
            channel.TrackPendingWhile(() => Enabled); // the recorder keeps pending amounts only for a gate that will acknowledge them
        }

        if (!Enabled)
        {
            return;
        }

        var snapshot = await counters.GetAsync(scope.Tenant, ct);
        var limits = EffectiveQuotas.Combine(snapshot.Limits.Any ? snapshot.Limits : null, options.CurrentValue.Quotas.Defaults.ToQuotas(), scope.Settings.Settings.Quotas);
        if (!limits.Any)
        {
            return;
        }

        if (limits.CostPerDay is not null || limits.CostPerMonth is not null)
        {
            var table = prices.Current;
            var unpriced = scope.Models.FirstOrDefault(m => table.Find(m.Reference) is null);
            if (unpriced is not null)
            {
                throw new ModelNotPermittedException(
                    $"The tenant has a cost quota and the model '{unpriced.Reference}' has no price, so the quota cannot be evaluated for this call. Add a price for it.", unpriced.Reference);
            }
        }

        var now = time.GetUtcNow();
        var pending = recorder.GetPending(scope.Tenant, now);
        QuotaExceededException? refusal = null;
        foreach (var kind in Enum.GetValues<QuotaKind>())
        {
            if (limits.Get(kind) is not { } limit)
            {
                continue;
            }

            var used = snapshot.Used(kind) + kind switch
            {
                QuotaKind.TokensPerDay => pending.TokensToday,
                QuotaKind.TokensPerMonth => pending.TokensThisMonth,
                QuotaKind.CostPerDay => pending.CostToday,
                _ => pending.CostThisMonth,
            };
            if (used < limit)
            {
                continue;
            }

            var resetsAt = UsageAggregation.NextPeriod(kind, now);
            if (refusal is null || resetsAt > refusal.ResetsAt)
            {
                refusal = new QuotaExceededException(kind, limit, used, resetsAt, resetsAt - now);
            }
        }

        if (refusal is not null)
        {
            telemetry.QuotaRefusals.Add(1, new KeyValuePair<string, object?>("prism.gateway.quota.kind", WireNames.Quota(refusal.Quota)));
            throw refusal;
        }
    }
}
