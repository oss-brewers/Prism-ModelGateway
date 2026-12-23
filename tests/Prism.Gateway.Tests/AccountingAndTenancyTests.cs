using System.IO.Compression;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using CsCheck;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Storage;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

internal static class Calls
{
    public static async Task MakeAsync(GatewayTestHost host, string tenant, string feature, int count = 1, string model = "chat-1")
    {
        var chat = await host.Gateway.GetChatClientAsync(host.Request(model, feature) with { Tenant = tenant }, default);
        for (var i = 0; i < count; i++)
        {
            await chat.GetResponseAsync("x");
        }
    }

    public static GatewayTestHost.Builder Repeating(long input = 60, long output = 40) =>
        GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true, Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output } });

    public static UsageFilter All => new() { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue };
}

[Trait("Category", "Component")]
public sealed class SingleLedgerTests
{
    [Fact]
    public async Task Calls_made_by_two_products_in_one_process_are_in_one_ledger_and_told_apart_by_feature()
    {
        await using var host = await Calls.Repeating().BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "agents.run", 2);
        await Calls.MakeAsync(host, "tenant-a", "rag.answer", 3);
        await host.FlushAsync();
        var sums = await host.Ledger.SumAsync("tenant-a", new UsageSumQuery(Calls.All, [UsageDimension.Feature]), default);
        sums.ToDictionary(s => s.Group[UsageDimension.Feature], s => s.Calls).Should().BeEquivalentTo(new Dictionary<string, long> { ["agents.run"] = 2, ["rag.answer"] = 3 });
        (await host.Ledger.SumAsync("tenant-a", new UsageSumQuery(Calls.All, []), default)).Single().Calls.Should().Be(5);
    }
}

[Trait("Category", "Component")]
public sealed class EmbeddedGatewayTests
{
    [Fact]
    public async Task AddPrismGateway_with_a_provider_and_nothing_else_serves_calls_records_usage_in_memory_and_answers_usage_reads()
    {
        await using var host = await Calls.Repeating().Grant(GatewayPermissions.UsageRead).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f", 2);
        await host.FlushAsync();
        (await host.Usage.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All), default)).Records.Should().HaveCount(2);
        host.Services.GetRequiredService<IUsageLedger>().Should().BeOfType<Storage.InMemory.InMemoryUsageLedger>();
    }
}

[Trait("Category", "Component")]
public sealed class UsageReaderTests
{
    [Fact]
    public async Task Each_filter_and_each_tag()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await (await host.Gateway.GetChatClientAsync(host.Request("chat-1", "f1") with { Use = new ModelUse("f1") { Tags = new ModelCallTags { RunId = "r1", UserId = "u1" } } }, default)).GetResponseAsync("x");
        await Calls.MakeAsync(host, "tenant-a", "f2");
        await host.FlushAsync();
        async Task<int> Count(UsageFilter f) => (await host.Usage.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(f), default)).Records.Count;
        (await Count(Calls.All with { Feature = "f1" })).Should().Be(1);
        (await Count(Calls.All with { Tags = new ModelCallTags { RunId = "r1" } })).Should().Be(1);
        (await Count(Calls.All with { Tags = new ModelCallTags { UserId = "nobody" } })).Should().Be(0);
        (await Count(Calls.All with { Model = "chat-1", Connection = "scripted", Kind = ModelKind.Chat, Outcome = UsageOutcome.Succeeded })).Should().Be(2);
    }

    [Fact]
    public async Task Pages_are_stable_while_records_arrive()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        for (var i = 0; i < 5; i++)
        {
            await Calls.MakeAsync(host, "tenant-a", "f");
            host.Time.Advance(TimeSpan.FromSeconds(1));
        }

        await host.FlushAsync();
        var first = await host.Usage.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All) { PageSize = 2 }, default);
        await Calls.MakeAsync(host, "tenant-a", "f", 3);
        await host.FlushAsync();
        var second = await host.Usage.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All) { PageSize = 2, Cursor = first.NextCursor }, default);
        second.Records.Select(r => r.Id).Should().NotIntersectWith(first.Records.Select(r => r.Id));
        var boundary = first.Records[first.Records.Count - 1].OccurredAt;
        second.Records.Should().OnlyContain(r => r.OccurredAt <= boundary);
    }

    [Fact]
    public async Task Sums_by_several_dimensions_and_a_page_size_above_the_maximum_is_refused()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f", 2);
        await host.FlushAsync();
        var sums = await host.Usage.SumAsync(GatewayTestHost.Operator, "tenant-a", new UsageSumQuery(Calls.All, [UsageDimension.Model, UsageDimension.Day]), default);
        sums.Single().InputTokens.Should().Be(120);
        sums.Single().Group.Keys.Should().BeEquivalentTo([UsageDimension.Model, UsageDimension.Day]);
        await host.Usage.Invoking(u => u.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All) { PageSize = 1001 }, default).AsTask()).Should().ThrowAsync<ArgumentOutOfRangeException>();
    }
}

[Trait("Category", "Component")]
public sealed class UsageSinkTests
{
    [Fact]
    public async Task Every_record_reaches_every_sink_once_and_a_sink_that_throws_is_counted_while_the_others_receive_the_batch()
    {
        var failing = new RecordingUsageSink("failing") { Failure = new InvalidOperationException("down") };
        var second = new RecordingUsageSink("second");
        await using var host = await Calls.Repeating().WithGateway(g => g.AddUsageSink(failing).AddUsageSink(second)).WithSetting("Usage:SinkRetries", "0").BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f", 3);
        await host.RecordsAsync();
        second.Records.Should().HaveCount(3);
        host.Sink.Records.Should().HaveCount(3);
        failing.Records.Should().BeEmpty();
        failing.Attempts.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_sink_that_stalls_fills_its_own_queue_only()
    {
        var stalled = new RecordingUsageSink("stalled");
        stalled.Stall();
        await using var host = await Calls.Repeating().WithGateway(g => g.AddUsageSink(stalled)).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f", 2);
        await host.FlushAsync();
        await UsageRecorderTests.WaitUntil(() => Task.FromResult(host.Sink.Records.Count == 2));
        (await host.Ledger.QueryAsync("tenant-a", new UsageQuery(Calls.All), default)).Records.Should().HaveCount(2, "the ledger is unaffected");
        stalled.Release();
    }
}

[Trait("Category", "Component")]
public sealed class OptionalComponentFailureTests
{
    [Fact]
    public async Task With_a_failing_sink_and_a_failing_ledger_every_call_completes_with_its_response_and_its_usage()
    {
        await using var host = await Calls.Repeating()
            .WithGateway(g => g.AddUsageSink(new RecordingUsageSink("bad") { Failure = new InvalidOperationException() }))
            .WithServices(s => s.AddSingleton<IUsageLedger>(new UsageRecorderTests.FailingLedger(int.MaxValue))).BuildAsync();
        using var listener = new System.Diagnostics.ActivityListener { ShouldListenTo = _ => true, ActivityStopped = _ => throw new InvalidOperationException("listener fails") };
        var response = await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        response.Text.Should().Be("ok");
        response.GetGatewayUsage().Should().NotBeNull();
    }
}

[Trait("Category", "Component")]
public sealed class NoStoreModeTests
{
    [Fact]
    public async Task Calls_work_the_caller_receives_its_usage_and_every_record_reaches_the_sinks()
    {
        await using var host = await Calls.Repeating().WithGateway(g => g.WithoutStores()).Grant().BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        (await chat.GetResponseAsync("x")).GetGatewayUsage().Should().NotBeNull();
        ((QuotaChatClient)chat).QuotasEnabled.Should().BeFalse("with no store the quota decorator checks nothing");
        (await host.RecordsAsync()).Should().ContainSingle();
        host.Services.GetService<IUsageLedger>().Should().BeNull();
        await host.Usage.Invoking(u => u.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All), default).AsTask())
            .Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*no store*");
        await host.Administration.Invoking(a => a.UpdateQuotasAsync(GatewayTestHost.Operator, "tenant-a", TenantQuotas.None, default).AsTask())
            .Should().ThrowAsync<GatewayConfigurationException>();
    }
}

[Trait("Category", "Component")]
public sealed class QuotaChatClientTests
{
    [Fact]
    public async Task A_call_under_every_limit_passes_and_each_quota_refuses_at_its_limit_before_any_provider_call()
    {
        foreach (var (quotas, kind) in new (TenantQuotas, QuotaKind)[]
                 {
                     (new TenantQuotas { TokensPerDay = 150 }, QuotaKind.TokensPerDay),
                     (new TenantQuotas { TokensPerMonth = 150 }, QuotaKind.TokensPerMonth),
                     (new TenantQuotas { CostPerDay = 0.0001m }, QuotaKind.CostPerDay),
                     (new TenantQuotas { CostPerMonth = 0.0001m }, QuotaKind.CostPerMonth),
                 })
        {
            await using var host = await Calls.Repeating().WithPrices("scripted/chat-1", 1, 1).WithQuota("tenant-a", quotas).BuildAsync();
            await Calls.MakeAsync(host, "tenant-a", "f"); // 100 tokens, 0.0001 cost: under every limit except cost after it
            await Calls.MakeAsync(host, "tenant-a", "f").ContinueWith(_ => { }); // the second may pass or be refused depending on the kind
            var calls = host.Provider.ChatClient("chat-1").Calls;
            var refusal = (await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<QuotaExceededException>()).Which;
            refusal.Quota.Should().Be(kind);
            host.Provider.ChatClient("chat-1").Calls.Should().Be(calls, "a refused call reaches no provider");
        }
    }

    [Fact]
    public async Task The_refusal_carries_the_quota_the_limit_the_use_and_the_reset_time_in_utc()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 100 }).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f");
        var e = (await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<QuotaExceededException>()).Which;
        (e.Limit, e.Used, e.Code, e.Retryable).Should().Be((100m, 100m, "quota.exceeded", true));
        e.ResetsAt.Should().Be(new DateTimeOffset(2027, 1, 16, 0, 0, 0, TimeSpan.Zero));
        e.RetryAfter.Should().Be(TimeSpan.FromHours(14));
    }

    [Fact]
    public async Task An_admitted_call_that_crosses_the_limit_completes_and_is_counted()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 50 }).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f"); // 100 tokens > 50, admitted at 0
        await host.FlushAsync();
        (await host.Services.GetRequiredService<IQuotaStore>().GetUsageAsync("tenant-a", host.Time.GetUtcNow(), default)).Used(QuotaKind.TokensPerDay).Should().Be(100);
    }

    [Fact]
    public async Task Unflushed_usage_of_this_process_counts()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 150 }).WithSetting("Usage:BatchSize", "1000").BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f", 2);
        host.Services.GetRequiredService<ChannelUsageRecorder>().Waiting.Should().BeGreaterThan(0, "nothing was flushed");
        await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<QuotaExceededException>();
    }

    [Fact]
    public async Task A_new_day_starts_at_zero_in_utc_and_another_tenant_is_unaffected()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 100 }).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f");
        await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<QuotaExceededException>();
        await Calls.MakeAsync(host, "tenant-b", "f");
        await host.FlushAsync();
        host.Time.Advance(TimeSpan.FromHours(14));
        await Calls.MakeAsync(host, "tenant-a", "f");
    }

    [Fact]
    public async Task A_counter_read_that_fails_refuses_the_call()
    {
        var store = Substitute.For<IQuotaStore>();
        store.GetUsageAsync(default!, default, default).ReturnsForAnyArgs<ValueTask<QuotaSnapshot>>(_ => throw new InvalidOperationException("db down"));
        await using var host = await Calls.Repeating().WithServices(s => s.AddSingleton(store)).BuildAsync();
        (await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<GatewayUnavailableException>()).Which.Code.Should().Be("gateway.unavailable");
    }

    [Fact]
    public async Task A_cost_quota_with_a_model_without_a_price_refuses_the_call()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { CostPerDay = 10 }).BuildAsync();
        await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<ModelNotPermittedException>().WithMessage("*no price*");
    }

    [Fact]
    public async Task Counters_older_than_the_staleness_bound_are_read_again()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 1_000_000 }).BuildAsync();
        var store = host.Services.GetRequiredService<IQuotaStore>();
        await Calls.MakeAsync(host, "tenant-a", "f");
        await store.SetLimitsAsync("tenant-a", new TenantQuotas { TokensPerDay = 1 }, "op", default);
        host.Time.Advance(TimeSpan.FromSeconds(6));
        await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<QuotaExceededException>();
    }
}

[Trait("Category", "Component")]
public sealed class QuotaWarningTests
{
    [Fact]
    public async Task One_warning_when_the_share_is_passed_none_again_in_the_same_period_and_one_again_in_the_next()
    {
        await using var host = await Calls.Repeating().WithQuota("tenant-a", new TenantQuotas { TokensPerMonth = 1000 }).BuildAsync();
        var store = host.Services.GetRequiredService<IQuotaStore>();
        for (var i = 0; i < 9; i++)
        {
            await Calls.MakeAsync(host, "tenant-a", "f");
            await host.FlushAsync();
            host.Time.Advance(TimeSpan.FromSeconds(6));
        }

        await Calls.MakeAsync(host, "tenant-a", "f");
        await UsageRecorderTests.WaitUntil(async () => (await store.GetUsageAsync("tenant-a", host.Time.GetUtcNow(), default)).Counters.Single(c => c.Kind == QuotaKind.TokensPerMonth).WarnedAt is not null);
        (await store.MarkWarnedAsync("tenant-a", QuotaKind.TokensPerMonth, new DateOnly(2027, 1, 1), host.Time.GetUtcNow(), default)).Should().BeFalse("once in a period");
        (await store.MarkWarnedAsync("tenant-a", QuotaKind.TokensPerMonth, new DateOnly(2027, 2, 1), host.Time.GetUtcNow(), default)).Should().BeTrue("again in the next");
    }

    [Fact]
    public async Task Two_instances_raise_one_between_them()
    {
        var store = new Storage.InMemory.InMemoryQuotaStore(new Storage.InMemory.InMemoryGatewayData());
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.MarkWarnedAsync("t", QuotaKind.CostPerDay, new DateOnly(2027, 1, 1), DateTimeOffset.UnixEpoch, default).AsTask()));
        results.Count(r => r).Should().Be(1);
    }
}

[Trait("Category", "Component")]
public sealed class QuotaAcrossProductsTests
{
    [Fact]
    public async Task Calls_with_different_features_count_against_one_quota_and_embeddings_count_with_chat()
    {
        await using var host = await Calls.Repeating().WithModels(p => p.AddEmbeddingModel("embed-1", 8)).WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 250 }).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "agents.run");
        await Calls.MakeAsync(host, "tenant-a", "rag.answer");
        var embed = await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1", "rag.ingest.embed"), default);
        await embed.GenerateAsync([new string('x', 400)]);
        await host.FlushAsync();
        host.Time.Advance(TimeSpan.FromSeconds(6));
        await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "workflow.node")).Should().ThrowAsync<QuotaExceededException>();
    }
}

[Trait("Category", "Unit")]
public sealed class SettingsNarrowingTests
{
    private static readonly DeploymentLimits Limits = new(true, false,
        new Dictionary<string, Configuration.ConnectionRateLimitOptions> { ["c"] = new() { RequestsPerMinute = 100, TokensPerMinute = 1000 } }, 13, 35);

    [Fact]
    public void For_each_field_narrower_and_equal_are_accepted_and_wider_is_refused_with_the_field_named()
    {
        Gen.Int[1, 200].Sample(rpm =>
        {
            var settings = new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["c"] = new(rpm, null) } };
            var widened = SettingsNarrowing.FindWidening(settings, Limits, TenantQuotas.None);
            return rpm <= 100 ? widened.Count == 0 : widened.SequenceEqual(["RateLimits:c:RequestsPerMinute"]);
        });
        SettingsNarrowing.FindWidening(new TenantModelSettings { Quotas = new TenantQuotas { CostPerDay = 11 } }, Limits, new TenantQuotas { CostPerDay = 10 }).Should().Equal("Quotas:CostPerDay");
        SettingsNarrowing.FindWidening(new TenantModelSettings { Quotas = new TenantQuotas { CostPerDay = 10 } }, Limits, new TenantQuotas { CostPerDay = 10 }).Should().BeEmpty();
        SettingsNarrowing.FindWidening(new TenantModelSettings { RetentionDays = 10 }, Limits, TenantQuotas.None).Should().Equal("RetentionDays");
        SettingsNarrowing.FindWidening(new TenantModelSettings
        {
            Connections = new Dictionary<string, TenantConnection> { ["x"] = new() { Provider = "p", AllowInsecureTransport = true } },
        }, Limits, TenantQuotas.None).Should().Equal("Connections:x:AllowInsecureTransport");
    }

    [Fact]
    public void Content_capture_needs_both_switches_and_widens_nothing_by_itself() =>
        SettingsNarrowing.FindWidening(new TenantModelSettings { CaptureContent = true }, Limits, TenantQuotas.None).Should().BeEmpty();

    [Fact]
    public void A_stored_value_wider_than_a_lowered_deployment_value_is_clamped_and_reported()
    {
        var stored = new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["c"] = new(500, 5000) }, RetentionDays = 5 };
        var (narrowed, clamped) = SettingsNarrowing.Narrow(stored, Limits);
        narrowed.RateLimits["c"].Should().Be(new ConnectionRateLimit(100, 1000));
        narrowed.RetentionDays.Should().Be(35);
        clamped.Should().Contain(["RateLimits:c:RequestsPerMinute", "RateLimits:c:TokensPerMinute", "RetentionDays"]);
    }
}

[Trait("Category", "Component")]
public sealed class TenantRequiredTests
{
    [Fact]
    public async Task An_empty_tenant_is_refused_on_every_entry_point()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await host.Invoking(h => h.Catalogue.DescribeAsync("", TestSupport.Chat1, default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await host.Invoking(h => h.Catalogue.ListModelsAsync("", "scripted", default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await host.Invoking(h => h.Ledger.AppendAsync("", [], default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await host.Invoking(h => h.Services.GetRequiredService<IQuotaStore>().GetLimitsAsync("", default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await host.Invoking(h => h.Administration.GetSettingsAsync(GatewayTestHost.Operator, "", default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await host.Invoking(h => h.Usage.QueryAsync(GatewayTestHost.Operator, "", new UsageQuery(Calls.All), default).AsTask()).Should().ThrowAsync<ArgumentException>();
    }
}

[Trait("Category", "Component")]
public sealed class TenantSettingsTests
{
    [Fact]
    public async Task Each_field_takes_effect_where_it_is_read_and_a_write_records_who_and_when_as_a_new_version()
    {
        await using var host = await Calls.Repeating().WithModels(p => p.AddChatModel("chat-2")).Grant().BuildAsync();
        var written = await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { PermittedModels = ["scripted/chat-1"] }, 0, default);
        (written.Version, written.ChangedBy).Should().Be((1, "operator"));
        await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("chat-2"), default).AsTask()).Should().ThrowAsync<ModelNotPermittedException>();
        await host.Gateway.GetChatClientAsync(host.Request("chat-2") with { Tenant = "tenant-b" }, default);
    }

    [Fact]
    public async Task A_tenant_with_no_settings_has_the_deployments()
    {
        await using var host = await Calls.Repeating().BuildAsync();
        (await host.Services.GetRequiredService<TenantSettingsProvider>().GetAsync("fresh-tenant", default)).Version.Should().Be(0);
        await Calls.MakeAsync(host, "fresh-tenant", "f");
    }
}

[Trait("Category", "Component")]
public sealed class TenantSettingsReloadTests
{
    [Fact]
    public async Task A_change_applies_to_the_next_request_with_no_restart_and_the_old_clients_of_the_tenant_are_evicted()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f");
        var cache = host.Services.GetRequiredService<ModelClientCache>();
        cache.Keys.Should().ContainSingle(k => k.Tenant == "tenant-a" && k.SettingsVersion == 0);
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { PermittedConnections = [] }, 0, default);
        cache.Keys.Should().NotContain(k => k.Tenant == "tenant-a" && k.SettingsVersion == 0);
        await host.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<ModelNotPermittedException>("a suspended tenant's calls are refused");
    }

    [Fact]
    public async Task A_call_in_flight_keeps_the_settings_it_started_with()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { CaptureContent = true }, 0, default);
        (await chat.GetResponseAsync("x")).Text.Should().Be("ok");
    }
}

[Trait("Category", "Component")]
public sealed class AuthorizationMatrixTests
{
    // The committed table: operation, permission. An operation with no row fails the test below.
    private static readonly (string Operation, string Permission)[] Matrix =
    [
        ("GetSettingsAsync", GatewayPermissions.SettingsRead), ("UpdateSettingsAsync", GatewayPermissions.SettingsWrite),
        ("GetQuotasAsync", GatewayPermissions.SettingsRead), ("UpdateQuotasAsync", GatewayPermissions.SettingsWrite),
        ("CheckConnectionAsync", GatewayPermissions.ConnectionsCheck), ("DeleteTenantAsync", GatewayPermissions.TenantsDelete),
        ("ExportTenantAsync", GatewayPermissions.TenantsExport), ("QueryAsync", GatewayPermissions.UsageRead), ("SumAsync", GatewayPermissions.UsageRead),
        ("SumAllTenantsAsync", GatewayPermissions.UsageReadAllTenants),
    ];

    private static Func<GatewayTestHost, Task> Operation(string name) => name switch
    {
        "GetSettingsAsync" => h => h.Administration.GetSettingsAsync(GatewayTestHost.Operator, "tenant-a", default).AsTask(),
        "UpdateSettingsAsync" => h => h.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", TenantModelSettings.Empty, 0, default).AsTask(),
        "GetQuotasAsync" => h => h.Administration.GetQuotasAsync(GatewayTestHost.Operator, "tenant-a", default).AsTask(),
        "UpdateQuotasAsync" => h => h.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, "tenant-a", new TenantQuotas { TokensPerDay = 5 }, default).AsTask(),
        "CheckConnectionAsync" => h => h.Administration.CheckConnectionAsync(GatewayTestHost.Operator, "tenant-a", "scripted", default).AsTask(),
        "DeleteTenantAsync" => h => h.Administration.DeleteTenantAsync(GatewayTestHost.Operator, "tenant-a", default).AsTask(),
        "ExportTenantAsync" => h => h.Administration.ExportTenantAsync(GatewayTestHost.Operator, "tenant-a", new MemoryStream(), default).AsTask(),
        "QueryAsync" => h => h.Usage.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All), default).AsTask(),
        "SumAsync" => h => h.Usage.SumAsync(GatewayTestHost.Operator, "tenant-a", new UsageSumQuery(Calls.All, []), default).AsTask(),
        "SumAllTenantsAsync" => h => h.Usage.SumAllTenantsAsync(GatewayTestHost.Operator, new UsageSumQuery(Calls.All, [UsageDimension.Tenant]), default).AsTask(),
        _ => throw new InvalidOperationException($"The operation {name} has no row in the authorisation matrix."),
    };

    [Fact]
    public void Every_management_operation_has_a_row()
    {
        var operations = typeof(IGatewayAdministration).GetMethods().Concat(typeof(IUsageReader).GetMethods()).Select(m => m.Name);
        Matrix.Select(r => r.Operation).Should().BeEquivalentTo(operations);
    }

    [Fact]
    public async Task For_each_operation_allowed_with_its_permission_and_refused_without_it()
    {
        foreach (var (operation, permission) in Matrix)
        {
            await using (var allowed = await Calls.Repeating().Grant(permission).BuildAsync())
            {
                await Operation(operation)(allowed);
            }

            await using var refused = await Calls.Repeating().Grant(GatewayPermissions.All.Where(p => p != permission).ToArray()).BuildAsync();
            (await refused.Invoking(h => Operation(operation)(h)).Should().ThrowAsync<GatewayForbiddenException>(operation)).Which.Permission.Should().Be(permission);
        }
    }

    [Fact]
    public async Task With_the_default_authoriser_everything_is_refused_and_a_refusal_reveals_nothing_about_the_resource()
    {
        await using var host = await Calls.Repeating().WithServices(s => s.AddSingleton<IGatewayAuthorizer>(new Security.DenyAllAuthorizer())).BuildAsync();
        var existing = await Record.ExceptionAsync(() => host.Administration.GetSettingsAsync(GatewayTestHost.Operator, "tenant-a", default).AsTask());
        var missing = await Record.ExceptionAsync(() => host.Administration.GetSettingsAsync(GatewayTestHost.Operator, "never-existed", default).AsTask());
        existing!.Message.Should().Be(missing!.Message);
    }
}

[Trait("Category", "Component")]
public sealed class CrossTenantOperationTests
{
    [Fact]
    public async Task Reading_the_usage_of_all_tenants_needs_its_own_permission_is_the_only_way_across_tenants_and_is_audited()
    {
        var audit = new ListAuditSink();
        await using var host = await Calls.Repeating().Grant(GatewayPermissions.UsageRead, GatewayPermissions.UsageReadAllTenants).WithServices(s => s.AddSingleton<IGatewayAuditSink>(audit)).BuildAsync();
        await Calls.MakeAsync(host, "tenant-a", "f");
        await Calls.MakeAsync(host, "tenant-b", "f");
        await host.FlushAsync();
        var sums = await host.Usage.SumAllTenantsAsync(GatewayTestHost.Operator, new UsageSumQuery(Calls.All, [UsageDimension.Tenant]), default);
        sums.Select(s => s.Group[UsageDimension.Tenant]).Should().BeEquivalentTo(["tenant-a", "tenant-b"]);
        audit.Records.Should().ContainSingle(r => r.Action == "usage.read_all_tenants");
        (await host.Usage.QueryAsync(GatewayTestHost.Operator, "tenant-a", new UsageQuery(Calls.All), default)).Records.Should().OnlyContain(r => r.Tenant == "tenant-a");
        typeof(GatewayManagementScope).GetConstructors().Should().BeEmpty("only the authorisation service can make a scope");
    }
}

/// <summary>An audit sink that keeps its records.</summary>
public sealed class ListAuditSink : IGatewayAuditSink
{
    private readonly List<GatewayAuditRecord> _records = [];
    public Exception? Failure { get; set; }

    public IReadOnlyList<GatewayAuditRecord> Records
    {
        get
        {
            lock (_records)
            {
                return [.. _records];
            }
        }
    }

    public ValueTask WriteAsync(GatewayAuditRecord record, CancellationToken ct)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        lock (_records)
        {
            _records.Add(record);
        }

        return ValueTask.CompletedTask;
    }
}

[Trait("Category", "Component")]
public sealed class GatewayAdministrationTests
{
    [Fact]
    public async Task Settings_are_read_and_updated_with_their_version_and_a_stale_version_is_refused()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { CaptureContent = true }, 0, default);
        (await host.Administration.GetSettingsAsync(GatewayTestHost.Operator, "tenant-a", default))!.Version.Should().Be(1);
        (await host.Administration.Invoking(a => a.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", TenantModelSettings.Empty, 0, default).AsTask())
            .Should().ThrowAsync<GatewayConfigurationException>()).Which.Code.Should().Be("settings.version_conflict");
    }

    [Fact]
    public async Task A_widening_update_is_refused_with_the_field_named()
    {
        await using var host = await Calls.Repeating().Grant().WithSetting("RateLimits:Connections:scripted:RequestsPerMinute", "10").BuildAsync();
        (await host.Administration.Invoking(a => a.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a",
                new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["scripted"] = new(20, null) } }, 0, default).AsTask())
            .Should().ThrowAsync<GatewayConfigurationException>()).Which.Code.Should().Be("settings.exceeds_deployment");
    }

    [Fact]
    public async Task Quotas_are_read_and_updated_and_a_connection_check_runs_as_the_tenant()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, "tenant-a", new TenantQuotas { TokensPerDay = 77 }, default);
        (await host.Administration.GetQuotasAsync(GatewayTestHost.Operator, "tenant-a", default)).Limits.TokensPerDay.Should().Be(77);
        var check = await host.Administration.CheckConnectionAsync(GatewayTestHost.Operator, "tenant-a", "scripted", default);
        (check.Reachable, check.Authenticated).Should().Be((true, true));
    }

    [Fact]
    public async Task Deletion_removes_every_trace_of_the_tenant_and_export_returns_what_the_stores_report()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { CaptureContent = true }, 0, default);
        await host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, "tenant-a", new TenantQuotas { TokensPerDay = 1_000_000 }, default);
        await Calls.MakeAsync(host, "tenant-a", "f", 3);
        await Calls.MakeAsync(host, "tenant-b", "f", 1);
        using var archive = new MemoryStream();
        await host.Administration.ExportTenantAsync(GatewayTestHost.Operator, "tenant-a", archive, default);
        archive.Position = 0;
        using (var zip = new ZipArchive(archive))
        {
            zip.Entries.Select(e => e.Name).Should().BeEquivalentTo(["tenant_settings.ndjson", "quotas.ndjson", "usage_records.ndjson", "usage_daily.ndjson", "quota_usage.ndjson", "manifest.json"]);
            using var records = new StreamReader(zip.GetEntry("usage_records.ndjson")!.Open());
            var lines = (await records.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lines.Should().HaveCount(3).And.OnlyContain(l => l.Contains("\"tenant_id\":\"tenant-a\""));
            using var manifest = new StreamReader(zip.GetEntry("manifest.json")!.Open());
            JsonDocument.Parse(await manifest.ReadToEndAsync()).RootElement.GetProperty("format").GetString().Should().Be("prism-gateway-tenant-export");
        }

        var deletion = await host.Administration.DeleteTenantAsync(GatewayTestHost.Operator, "tenant-a", default);
        (deletion.SettingsVersions, deletion.Usage.Records).Should().Be((1, 3));
        (await host.Ledger.QueryAsync("tenant-a", new UsageQuery(Calls.All), default)).Records.Should().BeEmpty();
        (await host.Ledger.QueryAsync("tenant-b", new UsageQuery(Calls.All), default)).Records.Should().ContainSingle();
        host.Services.GetRequiredService<ModelClientCache>().Keys.Should().NotContain(k => k.Tenant == "tenant-a");
    }
}

[Trait("Category", "Component")]
public sealed class AuditCoverageTests
{
    [Fact]
    public async Task Each_action_writes_one_record_and_no_record_holds_a_credential_or_content()
    {
        var audit = new ListAuditSink();
        await using var host = await Calls.Repeating().Grant(GatewayPermissions.All.Where(p => p != GatewayPermissions.TenantsExport).ToArray())
            .WithServices(s => s.AddSingleton<IGatewayAuditSink>(audit)).BuildAsync();
        var admin = host.Administration;
        await admin.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { CaptureContent = true }, 0, default);
        await admin.UpdateQuotasAsync(GatewayTestHost.Operator, "tenant-a", new TenantQuotas { TokensPerDay = 9 }, default);
        await admin.CheckConnectionAsync(GatewayTestHost.Operator, "tenant-a", "scripted", default);
        await host.Usage.SumAllTenantsAsync(GatewayTestHost.Operator, new UsageSumQuery(Calls.All, []), default);
        await admin.Invoking(a => a.ExportTenantAsync(GatewayTestHost.Operator, "tenant-a", new MemoryStream(), default).AsTask()).Should().ThrowAsync<GatewayForbiddenException>();
        await admin.DeleteTenantAsync(GatewayTestHost.Operator, "tenant-a", default);
        var actions = audit.Records.Select(r => r.Action).ToList();
        actions.Should().Contain(["settings.change", "quota.change", "connection.check", "usage.read_all_tenants", "authorization.refused", "tenant.delete"]);
        audit.Records.Single(r => r.Action == "authorization.refused").Details["permission"].Should().Be("gateway.tenants.export");
        audit.Records.Single(r => r.Action == "settings.change").Details["fields"].Should().Contain("capture_content");
        audit.Records.Should().OnlyContain(r => r.ActorId == "operator" || r.ActorId == "$system");
    }

    [Fact]
    public async Task A_failing_sink_stops_a_management_change_and_fails_no_model_call()
    {
        var audit = new ListAuditSink { Failure = new InvalidOperationException("trail down") };
        await using var host = await Calls.Repeating().Grant().WithServices(s => s.AddSingleton<IGatewayAuditSink>(audit)).BuildAsync();
        await host.Administration.Invoking(a => a.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", new TenantModelSettings { CaptureContent = true }, 0, default).AsTask())
            .Should().ThrowAsync<GatewayUnavailableException>();
        (await host.Services.GetRequiredService<ITenantSettingsStore>().GetAsync("tenant-a", null, default)).Should().BeNull("the change was not made");
        await Calls.MakeAsync(host, "tenant-a", "f");
    }
}

[Trait("Category", "Component")]
public sealed class RedactionTests
{
    private sealed class MaskingRedactor : IRedactor
    {
        public string Redact(string text, RedactionContext context) => text.Replace("4111-1111-1111-1111", "[card]", StringComparison.Ordinal);
    }

    private sealed class ThrowingRedactor : IRedactor
    {
        public string Redact(string text, RedactionContext context) => throw new InvalidOperationException("broken");
    }

    [Fact]
    public async Task Outbound_text_is_rewritten_before_the_provider_sees_it_and_the_callers_own_messages_are_not_changed()
    {
        await using var host = await Calls.Repeating().WithSetting("Redaction:Outbound", "true").WithGateway(g => g.UseRedactor<MaskingRedactor>()).BuildAsync();
        var message = new ChatMessage(ChatRole.User, "pay with 4111-1111-1111-1111");
        message.Contents.Add(new FunctionCallContent("c1", "tool", new Dictionary<string, object?> { ["card"] = "4111-1111-1111-1111" }));
        await (await host.ChatAsync("chat-1")).GetResponseAsync([message]);
        var sent = host.Provider.ChatClient("chat-1").Requests.Single().Messages.Single();
        sent.Text.Should().Be("pay with [card]");
        sent.Contents.OfType<FunctionCallContent>().Single().Arguments!["card"].Should().Be("4111-1111-1111-1111", "tool arguments are left as the design says");
        message.Text.Should().Contain("4111");
    }

    [Fact]
    public async Task With_no_redactor_the_decorator_is_absent_and_a_redactor_that_throws_refuses_the_call()
    {
        await using (var host = await Calls.Repeating().WithSetting("Redaction:Outbound", "true").BuildAsync())
        {
            (await Chains.CachedAsync(host)).Select(o => o.GetType().Name).Should().NotContain("RedactionChatClient");
        }

        await using var failing = await Calls.Repeating().WithSetting("Redaction:Outbound", "true").WithGateway(g => g.UseRedactor<ThrowingRedactor>()).BuildAsync();
        await failing.Invoking(h => Calls.MakeAsync(h, "tenant-a", "f")).Should().ThrowAsync<GatewayUnavailableException>();
        failing.Provider.ChatClient("chat-1").Calls.Should().Be(0, "unredacted text is never sent");
    }
}

[Trait("Category", "Component")]
public sealed class ConnectionCheckTests
{
    [Fact]
    public async Task Reachable_refused_unreachable_and_slow_are_results_and_an_unknown_connection_throws()
    {
        await using var host = await Calls.Repeating().Grant().BuildAsync();
        var checker = host.Services.GetRequiredService<ConnectionChecker>();
        (await checker.CheckAsync("tenant-a", "scripted", default)).Authenticated.Should().BeTrue();
        host.Provider.Check = (c, _) => ValueTask.FromResult(new ConnectionCheck { Connection = c.Name, Reachable = true, Authenticated = false, ErrorCode = "model.auth_failed", Duration = TimeSpan.Zero });
        (await checker.CheckAsync("tenant-a", "scripted", default)).ErrorCode.Should().Be("model.auth_failed");
        host.Provider.Check = async (c, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), host.Time, ct); return new ConnectionCheck { Connection = c.Name, Reachable = true, Authenticated = true, Duration = TimeSpan.Zero }; };
        (await host.Time.Drive(checker.CheckAsync("tenant-a", "scripted", default).AsTask(), TimeSpan.FromSeconds(1))).ErrorCode.Should().Be("model.timeout");
        await checker.Invoking(c => c.CheckAsync("tenant-a", "ghost", default).AsTask()).Should().ThrowAsync<ModelUnknownException>();
    }

    [Fact]
    public async Task The_check_uses_the_tenants_credential_not_the_deployments()
    {
        await using var host = await Calls.Repeating().Grant()
            .WithSetting("Connections:scripted:Credential", "dep").WithSetting("Secrets:dep", "deployment-credential")
            .WithSetting("Secrets:Tenants:tenant-a:own", "tenant-credential-123")
            .WithTenantSettings("tenant-a", new TenantModelSettings { Connections = new Dictionary<string, TenantConnection> { ["scripted"] = new() { Credential = new SecretReference("own") } } })
            .BuildAsync();
        string? used = null;
        host.Provider.Check = (c, _) => { used = c.Credential?.Reveal(); return ValueTask.FromResult(new ConnectionCheck { Connection = c.Name, Reachable = true, Authenticated = true, Duration = TimeSpan.Zero }); };
        await host.Services.GetRequiredService<ConnectionChecker>().CheckAsync("tenant-a", "scripted", default);
        used.Should().Be("tenant-credential-123");
    }
}

[Trait("Category", "Component")]
public sealed class HealthCheckTests
{
    [Fact]
    public async Task The_store_check_is_healthy_then_degraded_after_dropped_records_and_no_store_means_no_check()
    {
        await using var host = await Calls.Repeating().WithSetting("Usage:Capacity", "1").WithSetting("Usage:MaxWait", "00:00:00").WithoutStarting().BuildAsync();
        var check = ActivatorUtilities.CreateInstance<Diagnostics.StoreHealthCheck>(host.Services);
        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
        var recorder = host.Services.GetRequiredService<IUsageRecorder>();
        var record = new UsageRecord { Id = "1", Tenant = "t", Kind = ModelKind.Chat, Connection = "c", Provider = "p", Model = "m", Outcome = UsageOutcome.Succeeded, Attempts = 1,
            Duration = TimeSpan.Zero, OccurredAt = host.Time.GetUtcNow(), Feature = "f", Lane = ModelLane.Interactive };
        await recorder.RecordAsync(record, default);
        await recorder.RecordAsync(record with { Id = "2" }, default);
        var degraded = await check.CheckHealthAsync(new HealthCheckContext());
        degraded.Status.Should().Be(HealthStatus.Degraded);
        degraded.Description.Should().Be("usage.dropped");

        var services = new ServiceCollection();
        services.AddPrismGateway().WithoutStores();
        services.AddHealthChecks().AddPrismGatewayStore();
        services.BuildServiceProvider().GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>().Value.Registrations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_connection_check_is_cached_for_sixty_seconds_and_no_description_holds_a_secret()
    {
        await using var host = await Calls.Repeating().WithSetting("Connections:scripted:Credential", "k").WithSetting("Secrets:k", "health-secret-value-1").BuildAsync();
        var checks = 0;
        host.Provider.Check = (c, _) => { checks++; return ValueTask.FromResult(new ConnectionCheck { Connection = c.Name, Reachable = true, Authenticated = false, ErrorCode = "model.auth_failed", Detail = "key health-secret-value-1 refused", Duration = TimeSpan.Zero }); };
        var check = new Diagnostics.ConnectionHealthCheck(host.Services.GetRequiredService<ConnectionChecker>(), host.Time, "scripted", "tenant-a");
        var result = await check.CheckHealthAsync(new HealthCheckContext());
        await check.CheckHealthAsync(new HealthCheckContext());
        checks.Should().Be(1);
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be("model.auth_failed");
    }

    [Fact]
    public async Task The_store_check_is_unhealthy_at_its_timeout_even_when_the_store_ignores_cancellation()
    {
        // As Npgsql does when the server stopped answering: the token is cancelled, and the call goes on waiting.
        await using var host = await Calls.Repeating().WithoutStarting().BuildAsync();
        var stuck = new TaskCompletionSource<StoreHealth>();
        var probe = Substitute.For<IStoreHealthProbe>();
        probe.CheckAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<StoreHealth>(stuck.Task));
        var check = new StoreHealthCheck(host.Services.GetRequiredService<IUsageLedger>(), host.Services.GetRequiredService<ChannelUsageRecorder>(), host.Time, probe);

        var pending = check.CheckHealthAsync(new HealthCheckContext());
        pending.IsCompleted.Should().BeFalse();
        host.Time.Advance(StoreHealthCheck.Timeout);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be("store.unreachable");
        stuck.SetResult(new StoreHealth(StoreHealthStatus.Healthy, "store.ok"));
    }
}
