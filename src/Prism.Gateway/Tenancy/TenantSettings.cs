using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Storage;

namespace Prism.Gateway.Tenancy;

/// <summary>A tenant's settings after the narrowing rule, with the version they were read at.</summary>
internal sealed record EffectiveTenantSettings(string Tenant, int Version, TenantModelSettings Settings, IReadOnlyList<string> Clamped)
{
    public bool IsConnectionPermitted(string connection) =>
        Settings.PermittedConnections is null || Settings.PermittedConnections.Contains(connection, StringComparer.Ordinal);

    public bool IsModelPermitted(ModelRef model)
    {
        if (!IsConnectionPermitted(model.Connection))
        {
            return false;
        }

        if (Settings.PermittedModels is null)
        {
            return true;
        }

        var text = model.ToString();
        var wildcard = model.Connection + "/*";
        return Settings.PermittedModels.Any(p => string.Equals(p, text, StringComparison.Ordinal) || string.Equals(p, wildcard, StringComparison.Ordinal));
    }
}

/// <summary>What the deployment allows, against which a tenant's settings are narrowed (design 06, section 2).</summary>
internal sealed record DeploymentLimits(
    bool AllowTenantConnections,
    bool AllowTenantInsecureTransport,
    IReadOnlyDictionary<string, ConnectionRateLimitOptions> RateLimits,
    int RetentionMonths,
    int MinRetentionDays)
{
    public static DeploymentLimits From(PrismGatewayOptions options) => new(
        options.Tenancy.AllowTenantConnections,
        options.Tenancy.AllowTenantInsecureTransport,
        options.RateLimits.Connections,
        options.Usage.RetentionMonths,
        options.Usage.MinRetentionDays);

    public int MaxRetentionDays => RetentionMonths * 31;
}

/// <summary>The rule that a tenant setting can only narrow what the deployment allows (GW-TEN-2).</summary>
internal static class SettingsNarrowing
{
    /// <summary>The fields of a write that would widen what the deployment allows. Empty when the write is acceptable.</summary>
    public static IReadOnlyList<string> FindWidening(TenantModelSettings settings, DeploymentLimits limits, TenantQuotas quotasInForce)
    {
        var fields = new List<string>();
        if (settings.Connections.Count > 0 && !limits.AllowTenantConnections)
        {
            fields.Add("Connections");
        }

        foreach (var (name, connection) in settings.Connections)
        {
            if (connection.AllowInsecureTransport && !limits.AllowTenantInsecureTransport)
            {
                fields.Add($"Connections:{name}:AllowInsecureTransport");
            }
        }

        foreach (var (connection, limit) in settings.RateLimits)
        {
            if (settings.Connections.TryGetValue(connection, out var own) && own.Provider is not null)
            {
                continue; // a connection of the tenant's own takes the tenant's limit alone
            }

            limits.RateLimits.TryGetValue(connection, out var deployment);
            if (limit.RequestsPerMinute is { } rpm && deployment?.RequestsPerMinute is { } maxRpm && rpm > maxRpm)
            {
                fields.Add($"RateLimits:{connection}:RequestsPerMinute");
            }

            if (limit.TokensPerMinute is { } tpm && deployment?.TokensPerMinute is { } maxTpm && tpm > maxTpm)
            {
                fields.Add($"RateLimits:{connection}:TokensPerMinute");
            }
        }

        if (settings.Quotas is { } cap)
        {
            foreach (var kind in Enum.GetValues<QuotaKind>())
            {
                if (cap.Get(kind) is { } value && quotasInForce.Get(kind) is { } inForce && value > inForce)
                {
                    fields.Add($"Quotas:{kind}");
                }
            }
        }

        if (settings.RetentionDays is { } days && (days < limits.MinRetentionDays || days > limits.MaxRetentionDays))
        {
            fields.Add("RetentionDays");
        }

        return fields;
    }

    /// <summary>Narrows stored settings that became wider than a lowered deployment value. Never throws.</summary>
    public static (TenantModelSettings Settings, IReadOnlyList<string> Clamped) Narrow(TenantModelSettings settings, DeploymentLimits limits)
    {
        var clamped = new List<string>();
        var connections = settings.Connections;
        if (connections.Count > 0)
        {
            var kept = new Dictionary<string, TenantConnection>(StringComparer.Ordinal);
            foreach (var (name, connection) in connections)
            {
                if (!limits.AllowTenantConnections)
                {
                    clamped.Add($"Connections:{name}");
                    continue;
                }

                if (connection.AllowInsecureTransport && !limits.AllowTenantInsecureTransport)
                {
                    clamped.Add($"Connections:{name}:AllowInsecureTransport");
                    kept[name] = connection with { AllowInsecureTransport = false };
                    continue;
                }

                kept[name] = connection;
            }

            connections = kept;
        }

        var rateLimits = new Dictionary<string, ConnectionRateLimit>(StringComparer.Ordinal);
        foreach (var (connection, limit) in settings.RateLimits)
        {
            if (connections.TryGetValue(connection, out var own) && own.Provider is not null)
            {
                rateLimits[connection] = limit;
                continue;
            }

            limits.RateLimits.TryGetValue(connection, out var deployment);
            var rpm = limit.RequestsPerMinute;
            var tpm = limit.TokensPerMinute;
            if (rpm is not null && deployment?.RequestsPerMinute is { } maxRpm && rpm > maxRpm)
            {
                clamped.Add($"RateLimits:{connection}:RequestsPerMinute");
                rpm = maxRpm;
            }

            if (tpm is not null && deployment?.TokensPerMinute is { } maxTpm && tpm > maxTpm)
            {
                clamped.Add($"RateLimits:{connection}:TokensPerMinute");
                tpm = maxTpm;
            }

            rateLimits[connection] = new ConnectionRateLimit(rpm, tpm);
        }

        var retention = settings.RetentionDays;
        if (retention is { } days && (days < limits.MinRetentionDays || days > limits.MaxRetentionDays))
        {
            clamped.Add("RetentionDays");
            retention = Math.Clamp(days, limits.MinRetentionDays, limits.MaxRetentionDays);
        }

        // Routes keep the members that are still permitted, in order.
        var routes = new Dictionary<string, IReadOnlyList<ModelRef>>(StringComparer.Ordinal);
        var probe = new EffectiveTenantSettings(string.Empty, 0, settings, []);
        foreach (var (name, members) in settings.Routes)
        {
            var permitted = members.Where(probe.IsModelPermitted).ToList();
            if (permitted.Count != members.Count)
            {
                clamped.Add($"Routes:{name}");
            }

            routes[name] = permitted;
        }

        var defaults = settings.Defaults.Where(d => probe.IsModelPermitted(d.Value)).ToDictionary(d => d.Key, d => d.Value);
        if (defaults.Count != settings.Defaults.Count)
        {
            clamped.Add("Defaults");
        }

        return (settings with
        {
            Connections = connections,
            RateLimits = rateLimits,
            RetentionDays = retention,
            Routes = routes,
            Defaults = defaults,
        }, clamped);
    }
}

/// <summary>Caches each tenant's effective settings, and evicts them on a change (GW-TEN-7).</summary>
internal sealed class TenantSettingsProvider : IDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);
    private readonly ITenantSettingsStore? _store;
    private readonly IOptionsMonitor<PrismGatewayOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private readonly IDisposable? _subscription;

    public TenantSettingsProvider(IOptionsMonitor<PrismGatewayOptions> options, TimeProvider time, ILogger<TenantSettingsProvider> logger,
        ITenantSettingsStore? store = null, ITenantSettingsChanges? changes = null)
    {
        _store = store;
        _options = options;
        _time = time;
        _logger = logger;
        _subscription = changes?.Subscribe(Invalidate);
    }

    /// <summary>Raised with the tenant when its settings are evicted, so that its clients can be dropped.</summary>
    public event Action<string>? TenantChanged;

    public async ValueTask<EffectiveTenantSettings> GetAsync(string tenant, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(tenant, out var entry) && now - entry.ReadAt < _options.CurrentValue.Tenancy.SettingsCacheExpiry)
        {
            return entry.Settings;
        }

        TenantSettingsVersion? stored = null;
        if (_store is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ReadTimeout);
            try
            {
                stored = await _store.GetAsync(tenant, null, timeout.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not ArgumentException)
            {
                throw new GatewayUnavailableException("The tenant's settings could not be read. A retry can succeed.", ex);
            }
        }

        var limits = DeploymentLimits.From(_options.CurrentValue);
        var (narrowed, clamped) = SettingsNarrowing.Narrow(stored?.Settings ?? TenantModelSettings.Empty, limits);
        if (clamped.Count > 0)
        {
            Log.SettingsClamped(_logger, tenant, string.Join(", ", clamped));
        }

        var effective = new EffectiveTenantSettings(tenant, stored?.Version ?? 0, narrowed, clamped);
        if (entry is not null && entry.Settings.Version != effective.Version)
        {
            TenantChanged?.Invoke(tenant);
        }

        _cache[tenant] = new Entry(effective, now);
        return effective;
    }

    public void Invalidate(string tenant)
    {
        _cache.TryRemove(tenant, out _);
        TenantChanged?.Invoke(tenant);
    }

    public void Dispose() => _subscription?.Dispose();

    private sealed record Entry(EffectiveTenantSettings Settings, DateTimeOffset ReadAt);
}
