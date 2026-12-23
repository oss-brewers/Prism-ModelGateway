using Microsoft.Extensions.Logging;

namespace Prism.Gateway.Diagnostics;

/// <summary>Source-generated log messages with stable event identifiers (GW-OBS-3). No credential and no content.</summary>
internal static partial class Log
{
    [LoggerMessage(EventId = 1001, EventName = "CallFailed", Level = LogLevel.Warning,
        Message = "Model call failed: tenant {Tenant}, model {Model}, feature {Feature}, code {Code}, attempts {Attempts}, provider request {ProviderRequestId}")]
    public static partial void CallFailed(ILogger logger, string tenant, string model, string feature, string code, int attempts, string? providerRequestId);

    [LoggerMessage(EventId = 1002, EventName = "Retry", Level = LogLevel.Debug,
        Message = "Retrying model {Model} after {Code}; attempt {Attempt}, delay {Delay}")]
    public static partial void Retry(ILogger logger, string model, string code, int attempt, TimeSpan delay);

    [LoggerMessage(EventId = 1003, EventName = "Fallback", Level = LogLevel.Warning,
        Message = "Falling back from model {From} to {To} after {Code}")]
    public static partial void Fallback(ILogger logger, string from, string to, string code);

    [LoggerMessage(EventId = 1004, EventName = "ClientBuilt", Level = LogLevel.Debug,
        Message = "Built the pipeline of {Model} for tenant {Tenant}")]
    public static partial void ClientBuilt(ILogger logger, string model, string tenant);

    [LoggerMessage(EventId = 1005, EventName = "CredentialRefused", Level = LogLevel.Warning,
        Message = "The credential of connection {Connection} was refused for tenant {Tenant}; the cached client is removed")]
    public static partial void CredentialRefused(ILogger logger, string connection, string tenant);

    [LoggerMessage(EventId = 2001, EventName = "UsageDropped", Level = LogLevel.Warning,
        Message = "Usage records were dropped: {Count}, reason {Reason}")]
    public static partial void UsageDropped(ILogger logger, long count, string reason);

    [LoggerMessage(EventId = 2002, EventName = "LedgerFailed", Level = LogLevel.Error,
        Message = "The usage ledger refused an append for tenant {Tenant} after {Attempts} tries; {Count} records dropped")]
    public static partial void LedgerFailed(ILogger logger, Exception exception, string tenant, int attempts, int count);

    [LoggerMessage(EventId = 2003, EventName = "SinkFailed", Level = LogLevel.Warning,
        Message = "The usage sink {Sink} failed; {Count} records dropped for it")]
    public static partial void SinkFailed(ILogger logger, Exception? exception, string sink, int count);

    [LoggerMessage(EventId = 2004, EventName = "RecorderStarted", Level = LogLevel.Information,
        Message = "The usage recorder started; ledger {Ledger}, quotas {Quotas}")]
    public static partial void RecorderStarted(ILogger logger, string ledger, string quotas);

    [LoggerMessage(EventId = 2005, EventName = "RecorderStopped", Level = LogLevel.Information,
        Message = "The usage recorder stopped; {Lost} records lost at shutdown")]
    public static partial void RecorderStopped(ILogger logger, long lost);

    [LoggerMessage(EventId = 2006, EventName = "PricesChanged", Level = LogLevel.Information,
        Message = "A price table took effect: version {Version}, {Entries} entries")]
    public static partial void PricesChanged(ILogger logger, string version, int entries);

    [LoggerMessage(EventId = 2007, EventName = "PricesRejected", Level = LogLevel.Error,
        Message = "A reloaded price table was rejected; the table in effect stays. {Errors}")]
    public static partial void PricesRejected(ILogger logger, string errors);

    [LoggerMessage(EventId = 3001, EventName = "QuotaWarning", Level = LogLevel.Warning,
        Message = "Tenant {Tenant} has used {Used} of its {Quota} quota of {Limit}")]
    public static partial void QuotaWarning(ILogger logger, string tenant, string quota, decimal used, decimal limit);

    [LoggerMessage(EventId = 3002, EventName = "QuotaWarningMarkFailed", Level = LogLevel.Warning,
        Message = "The quota warning mark of tenant {Tenant} could not be written; it is tried again after the next read")]
    public static partial void QuotaWarningMarkFailed(ILogger logger, Exception exception, string tenant);

    [LoggerMessage(EventId = 4001, EventName = "SettingsClamped", Level = LogLevel.Warning,
        Message = "Stored settings of tenant {Tenant} are wider than the deployment allows and were narrowed: {Fields}")]
    public static partial void SettingsClamped(ILogger logger, string tenant, string fields);

    [LoggerMessage(EventId = 4002, EventName = "InsecureConnection", Level = LogLevel.Warning,
        Message = "The connection {Connection} uses plain-text transport")]
    public static partial void InsecureConnection(ILogger logger, string connection);

    [LoggerMessage(EventId = 4003, EventName = "NoStores", Level = LogLevel.Information,
        Message = "Prism Gateway runs with no store: no ledger is kept and quotas are off")]
    public static partial void NoStores(ILogger logger);

    [LoggerMessage(EventId = 4004, EventName = "InMemoryQuotas", Level = LogLevel.Warning,
        Message = "Quotas are set with the in-memory stores: each process applies them to its own calls only")]
    public static partial void InMemoryQuotas(ILogger logger);

    [LoggerMessage(EventId = 5001, EventName = "Audit", Level = LogLevel.Information,
        Message = "Audit {Action} by {ActorKind}:{ActorId} on {TargetKind}:{TargetId} for tenant {Tenant}: {Outcome}")]
    public static partial void Audit(ILogger logger, string action, string actorKind, string actorId, string targetKind, string targetId, string tenant, string outcome);

    [LoggerMessage(EventId = 5002, EventName = "AuditFailed", Level = LogLevel.Error,
        Message = "An audit record {Action} could not be written")]
    public static partial void AuditFailed(ILogger logger, Exception exception, string action);
}
