using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;

namespace Prism.Gateway.Diagnostics;

/// <summary>The names the suite contract fixes (GW-PLT-8, design 07, section 1).</summary>
public static class GatewayTelemetryNames
{
    /// <summary>The activity source and the meter.</summary>
    public const string SourceName = "Prism.Gateway";

    /// <summary>The service name where the gateway runs as a host of its own.</summary>
    public const string ServiceName = "prism-gateway";

    /// <summary>The prefix of every metric.</summary>
    public const string MetricPrefix = "prism.gateway.";

    /// <summary>The configuration root.</summary>
    public const string ConfigurationRoot = "Prism:Gateway:";

    /// <summary>The span of a request.</summary>
    public const string CallSpan = "prism.gateway.call";

    /// <summary>The suite's tenant attribute.</summary>
    public const string TenantId = "prism.tenant.id";

    /// <summary>The suite's run attribute.</summary>
    public const string RunId = "prism.run.id";

    /// <summary>The suite's session attribute.</summary>
    public const string SessionId = "prism.session.id";

    /// <summary>The gateway's feature attribute.</summary>
    public const string Feature = "prism.gateway.feature";

    /// <summary>The gateway's lane attribute.</summary>
    public const string Lane = "prism.gateway.lane";

    /// <summary>The gateway's connection attribute.</summary>
    public const string Connection = "prism.gateway.connection";

    /// <summary>The gateway's route attribute.</summary>
    public const string Route = "prism.gateway.route";

    /// <summary>The gateway's attempts attribute.</summary>
    public const string Attempts = "prism.gateway.attempts";

    /// <summary>The gateway's outcome attribute.</summary>
    public const string Outcome = "prism.gateway.outcome";

    /// <summary>The prefix of the caller's other tags.</summary>
    public const string TagPrefix = "prism.gateway.tag.";

    /// <summary>The event of a retry.</summary>
    public const string RetryEvent = "prism.gateway.retry";

    /// <summary>The event of a fallback.</summary>
    public const string FallbackEvent = "prism.gateway.fallback";

    /// <summary>The event of a wait for a rate limit.</summary>
    public const string RateLimitWaitEvent = "prism.gateway.ratelimit.wait";

    /// <summary>The thirteen instruments of design 07, section 3, with their units.</summary>
    public static IReadOnlyList<(string Name, string Kind, string Unit)> Instruments { get; } =
    [
        ("prism.gateway.model.tokens", "Counter", "{token}"),
        ("prism.gateway.model.cost", "Counter", "{currency}"),
        ("prism.gateway.model.errors", "Counter", "{attempt}"),
        ("prism.gateway.model.retries", "Counter", "{retry}"),
        ("prism.gateway.model.fallbacks", "Counter", "{fallback}"),
        ("prism.gateway.call.overhead", "Histogram", "s"),
        ("prism.gateway.ratelimit.waits", "Histogram", "s"),
        ("prism.gateway.ratelimit.refusals", "Counter", "{call}"),
        ("prism.gateway.quota.refusals", "Counter", "{call}"),
        ("prism.gateway.quota.warnings", "Counter", "{warning}"),
        ("prism.gateway.usage.dropped", "Counter", "{record}"),
        ("prism.gateway.usage.flush.duration", "Histogram", "s"),
        ("prism.gateway.clients.cached", "UpDownCounter", "{client}"),
    ];
}

/// <summary>The activity source and the meter named <c>Prism.Gateway</c>, on the diagnostics types of .NET only. One instance for each host.</summary>
public sealed class GatewayTelemetry : IDisposable
{
    /// <summary>The process-wide activity source. Activity sources are matched by name, so one is enough.</summary>
    public static readonly ActivitySource ActivitySource = new(GatewayTelemetryNames.SourceName, "1.0.0");

    private readonly bool _metricsByTenant;

    /// <summary>Creates the meter and its instruments.</summary>
    /// <param name="options">The gateway's options.</param>
    public GatewayTelemetry(IOptions<PrismGatewayOptions> options)
    {
        _metricsByTenant = options?.Value.Telemetry.MetricsByTenant ?? false;
        Meter = new Meter(new MeterOptions(GatewayTelemetryNames.SourceName) { Version = "1.0.0", Scope = this });
        Tokens = Meter.CreateCounter<long>("prism.gateway.model.tokens", "{token}", "Tokens as the provider reported them.");
        Cost = Meter.CreateCounter<double>("prism.gateway.model.cost", "{currency}", "The cost of calls that have a price.");
        Errors = Meter.CreateCounter<long>("prism.gateway.model.errors", "{attempt}", "Failed attempts.");
        Retries = Meter.CreateCounter<long>("prism.gateway.model.retries", "{retry}", "Retries.");
        Fallbacks = Meter.CreateCounter<long>("prism.gateway.model.fallbacks", "{fallback}", "Moves to the next model of a route.");
        CallOverhead = Meter.CreateHistogram<double>("prism.gateway.call.overhead", "s", "Time of a call spent in the gateway and not in the provider.");
        RateLimitWaits = Meter.CreateHistogram<double>("prism.gateway.ratelimit.waits", "s", "Time spent waiting for the gateway's own limit.");
        RateLimitRefusals = Meter.CreateCounter<long>("prism.gateway.ratelimit.refusals", "{call}", "Calls refused by the limit.");
        QuotaRefusals = Meter.CreateCounter<long>("prism.gateway.quota.refusals", "{call}", "Calls refused by a quota.");
        QuotaWarnings = Meter.CreateCounter<long>("prism.gateway.quota.warnings", "{warning}", "Quota warnings raised.");
        UsageDropped = Meter.CreateCounter<long>("prism.gateway.usage.dropped", "{record}", "Usage records that could not be queued or written.");
        FlushDuration = Meter.CreateHistogram<double>("prism.gateway.usage.flush.duration", "s", "The duration of one flush of the recorder.");
        ClientsCached = Meter.CreateUpDownCounter<long>("prism.gateway.clients.cached", "{client}", "Entries of the client cache.");
    }

    /// <summary>The meter of this host. Its scope is this instance.</summary>
    public Meter Meter { get; }

    internal Counter<long> Tokens { get; }
    internal Counter<double> Cost { get; }
    internal Counter<long> Errors { get; }
    internal Counter<long> Retries { get; }
    internal Counter<long> Fallbacks { get; }
    internal Histogram<double> CallOverhead { get; }
    internal Histogram<double> RateLimitWaits { get; }
    internal Counter<long> RateLimitRefusals { get; }
    internal Counter<long> QuotaRefusals { get; }
    internal Counter<long> QuotaWarnings { get; }
    internal Counter<long> UsageDropped { get; }
    internal Histogram<double> FlushDuration { get; }
    internal UpDownCounter<long> ClientsCached { get; }

    /// <summary>The dimensions every instrument of a call carries.</summary>
    internal TagList CallTags(string tenant, string operation, string model, string connection, string feature, ModelLane lane)
    {
        var tags = new TagList
        {
            { "gen_ai.operation.name", operation },
            { "gen_ai.request.model", model },
            { GatewayTelemetryNames.Connection, connection },
            { GatewayTelemetryNames.Feature, feature },
            { GatewayTelemetryNames.Lane, LaneName(lane) },
        };
        if (_metricsByTenant)
        {
            tags.Add(GatewayTelemetryNames.TenantId, tenant);
        }

        return tags;
    }

    internal static string LaneName(ModelLane lane) => lane == ModelLane.Background ? "background" : "interactive";

    internal static string OperationName(ModelKind kind) => kind switch
    {
        ModelKind.Embedding => "embeddings",
        ModelKind.Rerank => "rerank",
        _ => "chat",
    };

    /// <summary>Disposes the meter.</summary>
    public void Dispose() => Meter.Dispose();
}
