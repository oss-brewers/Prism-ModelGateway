using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Providers;
using Prism.Gateway.Security;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Diagnostics;

/// <summary>One row of the timeout inventory: a kind of call that leaves the process, the default bound on its time, the setting that changes it (null
/// for a fixed bound), and the extension points whose calls it bounds.</summary>
/// <param name="Name">The row's name, as the documentation lists it.</param>
/// <param name="Default">The default.</param>
/// <param name="Setting">The configuration key, or null when the bound is fixed.</param>
/// <param name="Bounds">The interfaces whose calls the row bounds.</param>
/// <param name="OnTimeout">What a timeout does.</param>
public sealed record TimeoutEntry(string Name, TimeSpan Default, string? Setting, IReadOnlyList<Type> Bounds, string OnTimeout);

/// <summary>Every call the gateway makes that leaves the process or waits on an extension point, with its default timeout (GW-NFR-REL-2, design 06
/// section 11). The values are written out here; a test holds each one equal to the default of its option, and every I/O interface of the abstractions to a row. The documentation publishes it.</summary>
public static class TimeoutInventory
{
    /// <summary>The bound on a check of a call or an operation that has no setting of its own: the tenant's settings, the connection source, the endpoint
    /// guard, the authoriser and the audit write.</summary>
    public static readonly TimeSpan Check = TimeSpan.FromSeconds(2);

    /// <summary>The bound on opening a connection to a provider.</summary>
    public static readonly TimeSpan Connect = TimeSpan.FromSeconds(10);

    /// <summary>The bound on a connection check: one small call to the provider.</summary>
    public static readonly TimeSpan ConnectionCheck = TimeSpan.FromSeconds(10);

    /// <summary>The bound on the store's health check.</summary>
    public static readonly TimeSpan Probe = TimeSpan.FromSeconds(5);

    /// <summary>The bound on a usage sink's queue draining when the host disposes of it.</summary>
    public static readonly TimeSpan SinkDrain = TimeSpan.FromSeconds(5);

    /// <summary>The bound on one command of a SQL store, which the store's own option sets.</summary>
    public static readonly TimeSpan StoreCommand = TimeSpan.FromSeconds(10);

    private const string Refused = "The call or operation is refused with gateway.unavailable";

    /// <summary>The rows.</summary>
    public static IReadOnlyList<TimeoutEntry> All { get; } =
    [
        new("An attempt", TimeSpan.FromSeconds(120), "Prism:Gateway:Retry:AttemptTimeout",
            [typeof(Microsoft.Extensions.AI.IChatClient), typeof(Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>), typeof(IReranker)],
            "The attempt fails with model.timeout and is retried while the total allows"),
        new("All attempts on one model", TimeSpan.FromSeconds(180), "Prism:Gateway:Retry:TotalTimeout", [typeof(IModelProvider)],
            "That model fails with model.timeout; a fallback has its own; the request's deadline bounds them all"),
        new("A connect", Connect, null, [typeof(IModelProvider)], "The attempt fails with model.unavailable"),
        new("A connection check", ConnectionCheck, null, [typeof(IModelProvider)], "The check reports connection.unreachable"),
        new("The tenant's settings", Check, null, [typeof(ITenantSettingsStore)], Refused),
        new("The connection source", Check, null, [typeof(IConnectionSource)], Refused),
        new("The quota read", TimeSpan.FromSeconds(2), "Prism:Gateway:Quotas:ReadTimeout", [typeof(IQuotaStore)], Refused),
        new("A secret read", TimeSpan.FromSeconds(5), "Prism:Gateway:Secrets:ReadTimeout", [typeof(ISecretProvider)], Refused),
        new("The endpoint guard", Check, null, [typeof(IEndpointGuard)], "The call is refused with endpoint.blocked"),
        new("The redactor", TimeSpan.FromSeconds(2), "Prism:Gateway:Redaction:Timeout", [typeof(IRedactor)], Refused),
        new("The authoriser", Check, null, [typeof(IGatewayAuthorizer)], "The operation is refused with forbidden"),
        new("The audit write of a management change", Check, null, [typeof(IGatewayAuditSink)], "The change is not made"),
        new("A store command", StoreCommand, "Prism:Gateway:Stores:PostgreSql:CommandTimeout",
            [typeof(IUsageLedger), typeof(ITenantDirectory), typeof(IGatewayManagementReader), typeof(IStoreHealthProbe)], "The command fails; an append is retried by the recorder"),
        new("A usage sink", TimeSpan.FromSeconds(10), "Prism:Gateway:Usage:SinkTimeout", [typeof(IUsageSink)], "The record is dropped for that sink and counted"),
        new("The recorder's drain at shutdown", TimeSpan.FromSeconds(10), "Prism:Gateway:Usage:ShutdownTimeout", [typeof(IUsageRecorder)],
            "Records still queued are counted as dropped"),
        new("A usage sink's drain at disposal", SinkDrain, null, [typeof(IUsageSink)], "Batches still queued for that sink are dropped"),
        new("A health check", Probe, null, [typeof(IStoreHealthProbe)], "The check reports unhealthy"),
    ];
}
