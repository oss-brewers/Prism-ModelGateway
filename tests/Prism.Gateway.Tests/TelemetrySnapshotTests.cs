using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

/// <summary>The span tree of a call, a call with a retry and a fallback, a streamed call and a refused call, against the committed snapshot
/// (GW-OBS-1). Set <c>PRISM_UPDATE_SNAPSHOTS=1</c> to rewrite the snapshot after an intended change, and review the difference.</summary>
[Trait("Category", "Component")]
[Collection("Telemetry")] // activity listeners are process-wide
public sealed class SpanTreeSnapshotTests
{
    // Tags whose values are stable and part of the contract; every other tag is shown by its name alone.
    private static readonly HashSet<string> ValuedTags =
    [
        "gen_ai.operation.name", "gen_ai.request.model", "gen_ai.response.model", "prism.gateway.outcome", "error.type", "prism.gateway.attempts",
        "prism.gateway.feature", "prism.gateway.connection", "prism.gateway.route", "prism.gateway.lane", "prism.run.id",
    ];

    // Tags that the libraries beneath add or leave out from one patch release to the next; the snapshot is of the gateway's shape.
    private static readonly HashSet<string> IgnoredTags = ["server.address", "server.port", "gen_ai.response.id", "gen_ai.response.finish_reasons", "gen_ai.provider.name", "gen_ai.system"];

    [Fact]
    public async Task The_span_trees_match_the_committed_snapshot()
    {
        using var collector = new TestSupport.ActivityCollector();
        var text = new StringBuilder();

        await using (var host = await Host("snap-plain").WithModel("chat-1", ScriptedResponse.WithText("ok")).BuildAsync())
        {
            var request = host.Request("chat-1", "snap.feature") with { Use = new ModelUse("snap.feature") { Tags = new ModelCallTags { RunId = "run-1" } } };
            await (await host.Gateway.GetChatClientAsync(request, default)).GetResponseAsync("x");
            Render(text, "a call", collector, "snap-plain");
        }

        await using (var host = await Host("snap-fallback").WithSetting("Retry:MaxAttempts", "2")
            .WithModels(p =>
            {
                p.AddChatModel("a", new ScriptedChatClient(ScriptedResponse.Failing(new ModelUnavailableException("503")), ScriptedResponse.Failing(new ModelUnavailableException("503"))));
                p.AddChatModel("b", new ScriptedChatClient(ScriptedResponse.WithText("ok")));
            })
            .WithSetting("Routes:main:0", "scripted/a").WithSetting("Routes:main:1", "scripted/b").BuildAsync())
        {
            await (await host.Gateway.GetChatClientAsync(host.Request("x", "snap.feature") with { Target = new ModelTarget.Route("main") }, default)).GetResponseAsync("x");
            Render(text, "a call with a retry and a fallback", collector, "snap-fallback");
        }

        await using (var host = await Host("snap-stream").WithModel("chat-1", ScriptedResponse.WithText("streamed text")).BuildAsync())
        {
            await foreach (var _ in (await host.Gateway.GetChatClientAsync(host.Request("chat-1", "snap.feature"), default)).GetStreamingResponseAsync("x"))
            {
            }

            Render(text, "a streamed call", collector, "snap-stream");
        }

        await using (var host = await Host("snap-refused").WithModel("chat-1", ScriptedResponse.WithText("ok")).WithQuota("snap-refused", new TenantQuotas { TokensPerDay = 0 }).BuildAsync())
        {
            await (await host.Gateway.GetChatClientAsync(host.Request("chat-1", "snap.feature"), default)).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<QuotaExceededException>();
            Render(text, "a refused call", collector, "snap-refused");
        }

        var actual = text.ToString().ReplaceLineEndings("\n");
        var path = SnapshotPath();
        if (Environment.GetEnvironmentVariable("PRISM_UPDATE_SNAPSHOTS") == "1")
        {
            await File.WriteAllTextAsync(path, actual);
        }

        File.Exists(path).Should().BeTrue("the snapshot is committed; run once with PRISM_UPDATE_SNAPSHOTS=1 to write it");
        actual.Should().Be((await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"));
    }

    private static GatewayTestHost.Builder Host(string tenant) =>
        GatewayTestHost.Create().WithTenant(tenant).WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0)));

    private static void Render(StringBuilder text, string title, TestSupport.ActivityCollector collector, string tenant)
    {
        var all = collector.Activities;
        var call = all.Single(a => a.OperationName == GatewayTelemetryNames.CallSpan && (string?)a.GetTagItem(GatewayTelemetryNames.TenantId) == tenant);
        text.Append("# ").Append(title).Append('\n');
        Node(text, call, all, 0);
        text.Append('\n');
    }

    private static void Node(StringBuilder text, Activity activity, IReadOnlyList<Activity> all, int depth)
    {
        text.Append(' ', depth * 2).Append(activity.OperationName).Append(" [").Append(activity.Kind).Append(']');
        if (activity.Status != ActivityStatusCode.Unset)
        {
            text.Append(" status=").Append(activity.Status);
        }

        text.Append('\n');
        foreach (var tag in activity.TagObjects.Where(t => !IgnoredTags.Contains(t.Key)).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            text.Append(' ', depth * 2 + 4).Append(tag.Key);
            if (ValuedTags.Contains(tag.Key) || tag.Key == GatewayTelemetryNames.TenantId)
            {
                text.Append(" = ").Append(Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture));
            }

            text.Append('\n');
        }

        foreach (var e in activity.Events)
        {
            text.Append(' ', depth * 2 + 4).Append("event ").Append(e.Name).Append('\n');
        }

        foreach (var child in all.Where(a => a.ParentSpanId == activity.SpanId && a.TraceId == activity.TraceId).OrderBy(a => a.StartTimeUtc))
        {
            Node(text, child, all, depth + 1);
        }
    }

    private static string SnapshotPath([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "Snapshots", "span-trees.txt");
}

/// <summary>The log scope of a call (GW-OBS-3, design 07 section 4), through a logger provider that reads external scopes as the console and
/// OpenTelemetry providers do.</summary>
[Trait("Category", "Component")]
[Collection("Telemetry")]
public sealed class LogScopeRecordTests
{
    [Fact]
    public async Task Every_log_record_of_a_call_carries_the_tenant_the_connection_the_model_the_feature_the_run_the_session_and_the_trace()
    {
        using var collector = new TestSupport.ActivityCollector();
        using var callerSource = new ActivitySource("Test.Scope.Caller");
        using var callerListener = new ActivityListener { ShouldListenTo = s => s.Name == "Test.Scope.Caller", Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
        ActivitySource.AddActivityListener(callerListener);
        var logs = new ScopeCapturingProvider();
        await using var host = await GatewayTestHost.Create().WithTenant("log-scope-1").WithSetting("Retry:MaxAttempts", "2")
            .WithServices(s => { s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0)); s.AddLogging(l => l.AddProvider(logs)); })
            .WithModel("chat-1", ScriptedResponse.Failing(new ModelUnavailableException("503")), ScriptedResponse.Failing(new ModelRequestException("400")))
            .BuildAsync();
        ActivityTraceId trace;
        using (var step = callerSource.StartActivity("agent step"))
        {
            trace = step!.TraceId;
            var request = host.Request("chat-1", "scope.feature") with
            {
                Use = new ModelUse("scope.feature") { Tags = new ModelCallTags { RunId = "run-5", SessionId = "session-5", UserId = "user-never-in-a-scope" } },
            };
            await (await host.Gateway.GetChatClientAsync(request, default)).Invoking(c => c.GetResponseAsync("PROMPT-MARKER")).Should().ThrowAsync<ModelRequestException>();
        }

        var ofTheCall = logs.Records.Where(r => r.Trace == trace && r.InCall).ToList(); // beneath prism.gateway.call; resolving the client comes before the call
        ofTheCall.Should().Contain(r => r.Id.Name == "CallFailed");
        foreach (var record in ofTheCall)
        {
            record.Scope.Should().Contain(new Dictionary<string, object?>
            {
                ["prism.tenant.id"] = "log-scope-1", ["prism.gateway.connection"] = "scripted", ["gen_ai.request.model"] = "chat-1",
                ["prism.gateway.feature"] = "scope.feature", ["prism.run.id"] = "run-5", ["prism.session.id"] = "session-5", ["trace_id"] = trace.ToHexString(),
            }, record.Id.Name);
            record.Scope.Values.Select(v => v?.ToString()).Should().NotContain(["user-never-in-a-scope", "PROMPT-MARKER"]);
        }
    }

    private sealed class ScopeCapturingProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
        private readonly List<(EventId Id, ActivityTraceId Trace, bool InCall, Dictionary<string, object?> Scope)> _records = [];

        public IReadOnlyList<(EventId Id, ActivityTraceId Trace, bool InCall, Dictionary<string, object?> Scope)> Records
        {
            get
            {
                lock (_records)
                {
                    return _records.ToList();
                }
            }
        }

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(ScopeCapturingProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var scope = new Dictionary<string, object?>();
                provider._scopes.ForEachScope((s, d) =>
                {
                    if (s is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        foreach (var (key, value) in pairs)
                        {
                            d[key] = value;
                        }
                    }
                }, scope);
                var inCall = false;
                for (var a = Activity.Current; a is not null; a = a.Parent)
                {
                    inCall |= a.OperationName == GatewayTelemetryNames.CallSpan;
                }

                lock (provider._records)
                {
                    provider._records.Add((eventId, Activity.Current?.TraceId ?? default, inCall, scope));
                }
            }
        }
    }
}
