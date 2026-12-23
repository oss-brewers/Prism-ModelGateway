using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Prism.Gateway.Management;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Diagnostics;

/// <summary>The check <c>prism-gateway-store</c> (design 07, section 6). It reveals a status and a stable code, never a connection string.</summary>
internal sealed class StoreHealthCheck(IUsageLedger ledger, ChannelUsageRecorder recorder, TimeProvider time, IStoreHealthProbe? probe = null) : IHealthCheck
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        StoreHealth? health = null;
        try
        {
            if (probe is not null)
            {
                health = await probe.CheckAsync(timeout.Token);
            }
            else
            {
                await ledger.QueryAsync("prism-health-probe", new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }) { PageSize = 1 }, timeout.Token);
            }
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("store.unreachable");
        }

        if (health is { Status: StoreHealthStatus.Unhealthy })
        {
            return HealthCheckResult.Unhealthy(health.Description);
        }

        var now = time.GetUtcNow();
        if (recorder.LedgerFailingSince is not null)
        {
            return HealthCheckResult.Degraded("ledger.retrying");
        }

        if (recorder.LastDropAt is { } dropped && now - dropped < TimeSpan.FromMinutes(5))
        {
            return HealthCheckResult.Degraded("usage.dropped");
        }

        if (health is { Status: StoreHealthStatus.Degraded })
        {
            return HealthCheckResult.Degraded(health.Description);
        }

        return HealthCheckResult.Healthy("store.ok");
    }
}

/// <summary>The opt-in check <c>prism-gateway-connection:&lt;name&gt;</c>: the connection check, with its result cached for 60 seconds.</summary>
internal sealed class ConnectionHealthCheck(ConnectionChecker checker, TimeProvider time, string connection, string tenant) : IHealthCheck
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, (HealthCheckResult Result, DateTimeOffset At)> Cache = new(StringComparer.Ordinal);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var key = $"{tenant}\0{connection}\0{checker.GetHashCode()}";
        var now = time.GetUtcNow();
        if (Cache.TryGetValue(key, out var hit) && now - hit.At < CacheFor)
        {
            return hit.Result;
        }

        HealthCheckResult result;
        try
        {
            var check = await checker.CheckAsync(tenant, connection, cancellationToken);
            result = !check.Reachable || !check.Authenticated
                ? HealthCheckResult.Unhealthy(check.ErrorCode ?? "connection.failed")
                : check.Duration > TimeSpan.FromSeconds(5) ? HealthCheckResult.Degraded("connection.slow") : HealthCheckResult.Healthy("connection.ok");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = HealthCheckResult.Unhealthy(ex is ModelException m ? m.Code : "connection.failed");
        }

        Cache[key] = (result, now);
        return result;
    }
}

/// <summary>Adds the gateway's health checks.</summary>
public static class GatewayHealthCheckExtensions
{
    /// <summary>Adds <c>prism-gateway-store</c>, tagged <c>ready</c>. With no store, nothing is added.</summary>
    /// <param name="builder">The health checks.</param>
    /// <returns>The builder.</returns>
    public static IHealthChecksBuilder AddPrismGatewayStore(this IHealthChecksBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var gateway = builder.Services.Where(d => d.ServiceType == typeof(PrismGatewayBuilder)).Select(d => d.ImplementationInstance).OfType<PrismGatewayBuilder>().FirstOrDefault();
        if (gateway?.StoreMode == GatewayStoreMode.None)
        {
            return builder;
        }

        return builder.Add(new HealthCheckRegistration("prism-gateway-store",
            sp => ActivatorUtilities.CreateInstance<StoreHealthCheck>(sp), HealthStatus.Unhealthy, ["ready"], StoreHealthCheck.Timeout));
    }

    /// <summary>Adds an opt-in check of one connection, as a tenant. It sends no prompt.</summary>
    /// <param name="builder">The health checks.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="tenant">The tenant whose credential is used.</param>
    /// <returns>The builder.</returns>
    public static IHealthChecksBuilder AddPrismGatewayConnection(this IHealthChecksBuilder builder, string connection, string tenant = GatewayTenants.Default)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Add(new HealthCheckRegistration($"prism-gateway-connection:{connection}",
            sp => new ConnectionHealthCheck(sp.GetRequiredService<ConnectionChecker>(), sp.GetRequiredService<TimeProvider>(), connection, tenant),
            HealthStatus.Unhealthy, ["connection"], ConnectionChecker.Timeout));
    }
}
