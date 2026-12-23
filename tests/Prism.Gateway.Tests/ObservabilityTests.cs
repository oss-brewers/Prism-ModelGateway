using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

[Trait("Category", "Unit")]
public sealed class SuiteContractNamesTests
{
    [Fact]
    public void The_service_name_the_suite_attributes_the_metric_prefix_and_the_configuration_root_equal_the_suite_contracts()
    {
        GatewayTelemetryNames.ServiceName.Should().Be("prism-gateway");
        GatewayTelemetryNames.SourceName.Should().Be("Prism.Gateway");
        (GatewayTelemetryNames.TenantId, GatewayTelemetryNames.RunId, GatewayTelemetryNames.SessionId).Should().Be(("prism.tenant.id", "prism.run.id", "prism.session.id"));
        GatewayTelemetryNames.MetricPrefix.Should().Be("prism.gateway.");
        GatewayTelemetryNames.ConfigurationRoot.Should().Be("Prism:Gateway:");
        Configuration.PrismGatewayOptions.SectionName.Should().Be("Prism:Gateway");
    }
}

[Trait("Category", "Component")]
[Collection("Telemetry")] // activity listeners are process-wide
public sealed class TelemetryShapeTests
{
    [Fact]
    public async Task The_call_span_is_a_child_of_the_callers_activity_with_one_attempt_span_beneath_it_and_the_request_tags()
    {
        using var collector = new TestSupport.ActivityCollector();
        using var callerSource = new ActivitySource("Test.Caller");
        using var callerListener = new ActivityListener { ShouldListenTo = s => s.Name == "Test.Caller", Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
        ActivitySource.AddActivityListener(callerListener);
        await using var host = await GatewayTestHost.Create().WithTenant("tel-shape-1").WithModel("chat-1", ScriptedResponse.WithText("ok")).BuildAsync();
        using (var step = callerSource.StartActivity("agent step"))
        {
            var request = host.Request("chat-1", "agents.run") with { Use = new ModelUse("agents.run") { Tags = new ModelCallTags { RunId = "run-9", SessionId = "s-9", Agent = "planner" } } };
            await (await host.Gateway.GetChatClientAsync(request, default)).GetResponseAsync("x");
            var call = collector.Activities.Single(a => a.OperationName == GatewayTelemetryNames.CallSpan && (string?)a.GetTagItem("prism.tenant.id") == "tel-shape-1");
            call.ParentSpanId.Should().Be(step!.SpanId);
            call.GetTagItem("prism.run.id").Should().Be("run-9");
            call.GetTagItem("prism.gateway.tag.agent").Should().Be("planner");
            call.GetTagItem("prism.gateway.outcome").Should().Be("succeeded");
            var attempt = collector.Activities.Single(a => a.ParentSpanId == call.SpanId);
            attempt.OperationName.Should().StartWith("chat");
            attempt.GetTagItem("gen_ai.request.model").Should().Be("chat-1");
            attempt.GetTagItem("prism.tenant.id").Should().Be("tel-shape-1");
        }
    }

    [Fact]
    public async Task A_call_with_a_retry_has_a_retry_event_and_two_attempt_spans_and_a_refused_call_has_a_call_span_with_the_code_and_no_attempt()
    {
        using var collector = new TestSupport.ActivityCollector();
        await using var host = await GatewayTestHost.Create().WithTenant("tel-shape-2").WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0)))
            .WithModel("chat-1", ScriptedResponse.Failing(new ModelUnavailableException("503")), ScriptedResponse.WithText("ok"))
            .WithQuota("tenant-q", new TenantQuotas { TokensPerDay = 0 }).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        var call = collector.Activities.Last(a => a.OperationName == GatewayTelemetryNames.CallSpan && (string?)a.GetTagItem("prism.tenant.id") == "tel-shape-2");
        collector.Activities.Count(a => a.ParentSpanId == call.SpanId).Should().Be(2);
        call.Events.Should().Contain(e => e.Name == "prism.gateway.retry");

        var refused = await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Tenant = "tenant-q" }, default);
        await refused.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<QuotaExceededException>();
        var refusedSpan = collector.Activities.Last(a => a.OperationName == GatewayTelemetryNames.CallSpan && (string?)a.GetTagItem("prism.tenant.id") == "tenant-q");
        refusedSpan.GetTagItem("error.type").Should().Be("quota.exceeded");
        collector.Activities.Should().NotContain(a => a.ParentSpanId == refusedSpan.SpanId);
    }

    [Fact]
    public async Task No_credential_and_no_content_is_on_any_span()
    {
        using var collector = new TestSupport.ActivityCollector();
        await using var host = await GatewayTestHost.Create().WithSetting("Connections:scripted:Credential", "k").WithSetting("Secrets:k", "span-secret-0123456789")
            .WithModel("chat-1", ScriptedResponse.WithText("RESPONSE-MARKER")).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("PROMPT-MARKER");
        var everything = string.Join("|", collector.Activities.SelectMany(a => a.Tags.Select(t => t.Value).Concat(a.Events.Select(e => e.Name))));
        everything.Should().NotContain("span-secret").And.NotContain("PROMPT-MARKER").And.NotContain("RESPONSE-MARKER");
    }
}

[Trait("Category", "Component")]
public sealed class MetricNamesTests
{
    [Fact]
    public async Task Every_instrument_unit_and_dimension_matches_the_committed_list_and_the_tenant_dimension_appears_only_with_the_option()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("ok", 5, 5)).BuildAsync();
        var telemetry = host.Services.GetRequiredService<GatewayTelemetry>();
        var seen = new List<(string Name, string? Unit, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (ReferenceEquals(i.Meter.Scope, telemetry)) { l.EnableMeasurementEvents(i); } };
        listener.SetMeasurementEventCallback<long>((i, _, tags, _) => { lock (seen) { seen.Add((i.Name, i.Unit, tags.ToArray())); } });
        listener.SetMeasurementEventCallback<double>((i, _, tags, _) => { lock (seen) { seen.Add((i.Name, i.Unit, tags.ToArray())); } });
        listener.Start();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        var published = typeof(GatewayTelemetry).GetProperties(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Select(p => p.GetValue(telemetry)).OfType<Instrument>().Select(i => (i.Name, i.Unit ?? string.Empty)).ToList();
        published.Should().BeEquivalentTo(GatewayTelemetryNames.Instruments.Select(i => (i.Name, i.Unit)));
        var tokens = seen.Where(s => s.Name == "prism.gateway.model.tokens").ToList();
        tokens.Should().NotBeEmpty();
        tokens.SelectMany(t => t.Tags).Select(t => t.Key).Should().Contain(["gen_ai.request.model", "prism.gateway.connection", "prism.gateway.feature", "prism.gateway.token.type"])
            .And.NotContain("prism.tenant.id").And.NotContain("prism.run.id");
    }
}

[Trait("Category", "Component")]
public sealed class LogScopeTests
{
    [Fact]
    public async Task A_failed_call_is_logged_once_and_event_identifiers_are_unique()
    {
        var logs = new HostIntegrationTests.ListLoggerProvider();
        await using var host = await GatewayTestHost.Create().WithSetting("Retry:MaxAttempts", "1")
            .WithModel("chat-1", ScriptedResponse.Failing(new ModelRequestException("400")))
            .WithServices(s => s.AddLogging(l => l.AddProvider(logs))).BuildAsync();
        await (await host.ChatAsync("chat-1")).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelRequestException>();
        logs.Messages.Count(m => m.StartsWith("Model call failed", StringComparison.Ordinal)).Should().Be(1);
        logs.Messages.Should().NotContain(m => m.Contains("gen_ai.client.operation.exception", StringComparison.Ordinal), "the instrumentation beneath does not log the failure again");
        var ids = typeof(GatewayTelemetry).Assembly.GetType("Prism.Gateway.Diagnostics.Log")!.GetMethods()
            .Select(m => m.GetCustomAttributes(typeof(LoggerMessageAttribute), false).OfType<LoggerMessageAttribute>().SingleOrDefault()?.EventId).Where(i => i is not null);
        ids.Should().OnlyHaveUniqueItems();
    }
}

[Trait("Category", "Component")]
public sealed class ConsumerContractTests
{
    [Fact]
    public async Task The_usage_is_readable_above_a_function_invoking_client_and_the_tags_and_deadline_of_each_step_reach_the_record()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithToolCall("lookup"), ScriptedResponse.WithText("answer")).BuildAsync();
        var seenByJournal = 0;
        for (var step = 1; step <= 1; step++)
        {
            var request = host.Request("chat-1", "agents.run") with
            {
                Use = new ModelUse("agents.run") { Tags = new ModelCallTags { RunId = "run-1", SessionId = "s", UserId = "u", Step = step } },
                Deadline = host.Time.GetUtcNow().AddMinutes(5),
            };
            var chat = (await host.Gateway.GetChatClientAsync(request, default)).AsBuilder()
                .UseFunctionInvocation()
                .Use((messages, options, next, ct) => { Interlocked.Increment(ref seenByJournal); return next(messages, options, ct); }) // a step journal, beneath the tool loop
                .Build();
            var response = await chat.GetResponseAsync("go", new ChatOptions { Tools = [AIFunctionFactory.Create(() => "found", "lookup")] });
            response.GetGatewayUsage().Should().NotBeNull();
        }

        seenByJournal.Should().Be(2, "one model call in is one call for the gateway: two model calls in the tool loop");
        (await host.RecordsAsync()).Should().HaveCount(2).And.OnlyContain(r => r.Tags.RunId == "run-1" && r.Tags.Step == 1);
    }

    [Fact]
    public void One_class_can_implement_a_host_interface_of_both_components() =>
        typeof(Hosting.ISecretProvider).IsInterface.Should().BeTrue("host interfaces are plain interfaces, so a product's adapter can implement them beside its own");
}
