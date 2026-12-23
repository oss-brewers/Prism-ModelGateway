using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;

namespace Prism.Gateway.Audit;

/// <summary>The default audit sink: a structured log record under the category <c>Prism.Gateway.Audit</c> (design 06, section 10).</summary>
public sealed class LoggingAuditSink : IGatewayAuditSink
{
    private readonly ILogger _logger;

    /// <summary>Creates the sink.</summary>
    /// <param name="loggers">The logger factory.</param>
    public LoggingAuditSink(ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        _logger = loggers.CreateLogger("Prism.Gateway.Audit");
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(GatewayAuditRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        Log.Audit(_logger, record.Action, record.ActorKind, record.ActorId, record.TargetKind, record.TargetId, record.Tenant, record.Outcome);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Writes one record for each action of design 06, section 10. A management change awaits its record before it takes effect.</summary>
internal sealed class GatewayAuditWriter(IGatewayAuditSink sink, TimeProvider time, ILogger<GatewayAuditWriter> logger)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _blockedRecently = new(StringComparer.Ordinal);

    /// <summary>Writes a record for a management operation. A failure refuses the operation (GW-SEC-8).</summary>
    public async ValueTask WriteRequiredAsync(ClaimsPrincipal caller, string tenant, string action, string targetKind, string targetId, string outcome,
        IReadOnlyDictionary<string, string>? details, CancellationToken ct)
    {
        var record = Build(caller, tenant, action, targetKind, targetId, outcome, details);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await sink.WriteAsync(record, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.AuditFailed(logger, ex, action);
            throw new GatewayUnavailableException($"The audit record '{action}' could not be written, so the operation was not carried out.", ex);
        }
    }

    /// <summary>Writes a record of what has already happened; tried three times, and a failure is logged.</summary>
    public async ValueTask WriteBestEffortAsync(GatewayAuditRecord record, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await sink.WriteAsync(record, ct);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (attempt >= 3)
                {
                    Log.AuditFailed(logger, ex, record.Action);
                    return;
                }
            }
        }
    }

    /// <summary>Audits a blocked endpoint, at most once a minute for a tenant and a connection.</summary>
    public async ValueTask EndpointBlockedAsync(string tenant, string connection, string host, string reason, CancellationToken ct)
    {
        var key = tenant + "\0" + connection;
        var now = time.GetUtcNow();
        if (_blockedRecently.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _blockedRecently[key] = now;
        await WriteBestEffortAsync(new GatewayAuditRecord
        {
            Tenant = tenant,
            At = now,
            ActorKind = "system",
            ActorId = GatewayTenants.System,
            Action = GatewayAuditActions.EndpointBlocked,
            TargetKind = "connection",
            TargetId = connection,
            Outcome = "denied",
            TraceId = Activity.Current?.TraceId.ToString(),
            Details = new Dictionary<string, string> { ["host"] = host, ["reason"] = reason },
        }, ct);
    }

    public GatewayAuditRecord Build(ClaimsPrincipal caller, string tenant, string action, string targetKind, string targetId, string outcome,
        IReadOnlyDictionary<string, string>? details)
    {
        var (kind, id) = Actor(caller);
        return new GatewayAuditRecord
        {
            Tenant = tenant,
            At = time.GetUtcNow(),
            ActorKind = kind,
            ActorId = id,
            Action = action,
            TargetKind = targetKind,
            TargetId = targetId,
            Outcome = outcome,
            TraceId = Activity.Current?.TraceId.ToString(),
            Details = details ?? new Dictionary<string, string>(),
        };
    }

    internal static (string Kind, string Id) Actor(ClaimsPrincipal caller)
    {
        var id = caller.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? caller.FindFirst("sub")?.Value ?? caller.Identity?.Name ?? "anonymous";
        var kind = caller.FindFirst("prism.actor_kind")?.Value
            ?? (id.StartsWith("system:", StringComparison.Ordinal) ? "service" : "user");
        return (kind, id);
    }
}
