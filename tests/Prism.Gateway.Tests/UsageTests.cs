using System.Reflection;
using System.Text.Json;
using CsCheck;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Storage;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

[Trait("Category", "Component")]
public sealed class UsageMeteringChatClientTests
{
    [Fact]
    public async Task One_record_for_a_call_that_succeeded_with_the_requests_tags_feature_and_lane()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("ok", 7, 3)).BuildAsync();
        var request = host.Request("chat-1", "agents.run") with
        {
            Use = new ModelUse("agents.run") { Lane = ModelLane.Background, Tags = new ModelCallTags { RunId = "run-1", SessionId = "s-1", Step = 2 } },
        };
        await (await host.Gateway.GetChatClientAsync(request, default)).GetResponseAsync("x");
        var record = (await host.RecordsAsync()).Should().ContainSingle().Which;
        (record.Tenant, record.Feature, record.Lane, record.Tags.RunId, record.Tags.Step, record.Outcome).Should().Be(("tenant-a", "agents.run", ModelLane.Background, "run-1", 2, UsageOutcome.Succeeded));
        (record.InputTokens, record.OutputTokens, record.Attempts, record.Provider).Should().Be((7L, 3L, 1, "scripted"));
        Guid.Parse(record.Id).Version.Should().Be(7);
    }

    [Fact]
    public async Task One_for_a_call_that_failed_after_reaching_a_provider_and_none_for_a_call_refused_before_any()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Retry:MaxAttempts", "1")
            .WithModel("chat-1", ScriptedResponse.Failing(new ModelRequestException("400"))).WithModels(p => p.AddChatModel("plain", capabilities: ModelCapabilities.None)).BuildAsync();
        await (await host.ChatAsync("chat-1")).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelRequestException>();
        await (await host.ChatAsync("plain")).Invoking(c => c.GetResponseAsync("x", new ChatOptions { Tools = [AIFunctionFactory.Create(() => 1, "f")] })).Should().ThrowAsync<ModelCapabilityException>();
        var record = (await host.RecordsAsync()).Should().ContainSingle().Which;
        (record.Outcome, record.ErrorCode).Should().Be((UsageOutcome.Failed, "model.bad_request"));
    }

    [Fact]
    public async Task Attempts_and_duration_include_retries_and_backoff()
    {
        await using var host = await GatewayTestHost.Create().WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0.99)))
            .WithModel("chat-1", ScriptedResponse.Failing(new ModelUnavailableException("503")), ScriptedResponse.WithText("ok")).BuildAsync();
        await host.Time.Drive((await host.ChatAsync("chat-1")).GetResponseAsync("x"), TimeSpan.FromMilliseconds(100));
        var record = (await host.RecordsAsync()).Single();
        record.Attempts.Should().Be(2);
        record.Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900), "the backoff of about a second is part of the call");
    }

    [Fact]
    public async Task A_cancelled_stream_is_recorded_with_what_the_provider_had_reported()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("a long answer here")).BuildAsync();
        await foreach (var _ in (await host.ChatAsync("chat-1")).GetStreamingResponseAsync("x"))
        {
            break;
        }

        (await host.RecordsAsync()).Single().Outcome.Should().Be(UsageOutcome.Cancelled);
    }

    [Fact]
    public async Task A_response_with_no_usage_has_no_counts_and_is_marked_so()
    {
        await using var host = await GatewayTestHost.Create().WithPrices("scripted/chat-1", 1, 1).WithModel("chat-1", new ScriptedResponse { Text = "ok", Usage = null }).BuildAsync();
        var usage = (await (await host.ChatAsync("chat-1")).GetResponseAsync("x")).GetGatewayUsage()!;
        usage.TokensReported.Should().BeFalse();
        usage.Cost.Should().BeNull("unknown is never counted as zero");
    }
}

[Trait("Category", "Unit")]
public sealed class UsageRecordShapeTests
{
    private static readonly string[] CommittedShape =
    [
        "Id:String", "Tenant:String", "Kind:ModelKind", "Connection:String", "Provider:String", "Model:String", "InputTokens:Int64", "OutputTokens:Int64",
        "CachedInputTokens:Int64", "CacheWriteTokens:Int64", "ReasoningTokens:Int64", "Units:Int64", "Cost:Nullable`1", "Currency:String", "PriceVersion:String",
        "Outcome:UsageOutcome", "ErrorCode:String", "Attempts:Int32", "Duration:TimeSpan", "OccurredAt:DateTimeOffset", "Feature:String", "Lane:ModelLane",
        "Tags:ModelCallTags", "TraceId:String", "QuotaTokens:Int64",
    ];

    [Fact]
    public void No_member_of_the_record_is_of_a_type_that_can_hold_message_content()
    {
        var forbidden = new[] { typeof(ChatMessage), typeof(AIContent), typeof(JsonElement), typeof(ChatResponse), typeof(Exception) };
        foreach (var property in typeof(UsageRecord).GetProperties())
        {
            property.PropertyType.Should().NotBe(typeof(object), property.Name);
            forbidden.Should().NotContain(f => f.IsAssignableFrom(property.PropertyType), property.Name);
            if (property.PropertyType != typeof(string))
            {
                property.PropertyType.IsAssignableTo(typeof(System.Collections.IEnumerable)).Should().BeFalse(property.Name);
            }
        }

        typeof(ModelCallTags).GetProperties().Where(p => p.PropertyType == typeof(string)).Should().OnlyContain(p => p.Name.EndsWith("Id", StringComparison.Ordinal) || p.Name == "Agent",
            "tags are identifiers, limited to 128 characters");
    }

    [Fact]
    public void The_committed_snapshot_of_the_records_shape() =>
        typeof(UsageRecord).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => $"{p.Name}:{p.PropertyType.Name}").Should().Equal(CommittedShape);

    [Fact]
    public async Task A_serialised_record_of_a_call_with_a_marker_in_its_prompt_and_response_does_not_contain_the_marker()
    {
        const string marker = "MARKER-7f3a9c";
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText($"answer {marker}")).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync($"prompt {marker}");
        JsonSerializer.Serialize((await host.RecordsAsync()).Single()).Should().NotContain(marker);
    }
}

[Trait("Category", "Component")]
public sealed class ModelCallUsageTests
{
    [Fact]
    public async Task The_usage_is_on_a_whole_response_on_the_last_update_and_on_the_assembled_response()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("a", 3, 1), ScriptedResponse.WithText("bb", 3, 2)).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        (await chat.GetResponseAsync("x")).GetGatewayUsage()!.Attempts.Should().Be(1);
        var updates = await chat.GetStreamingResponseAsync("x").ReadAllAsync();
        updates[^1].Contents.Should().BeEmpty("the last update holds nothing but the usage");
        updates[^1].GetGatewayUsage()!.OutputTokens.Should().Be(2);
        updates.Take(updates.Count - 1).Should().OnlyContain(u => u.GetGatewayUsage() == null);
        updates.ToChatResponse().Messages.Should().ContainSingle("the usage update adds no message");
    }

    [Fact]
    public async Task A_consumers_function_invoking_client_above_the_gateway_still_sees_it()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithToolCall("f"), ScriptedResponse.WithText("done")).BuildAsync();
        var chat = (await host.ChatAsync("chat-1")).AsBuilder().UseFunctionInvocation().Build();
        var response = await chat.GetResponseAsync("x", new ChatOptions { Tools = [AIFunctionFactory.Create(() => "r", "f")] });
        response.GetGatewayUsage().Should().NotBeNull();
    }
}

[Trait("Category", "Unit")]
public sealed class PriceTableTests
{
    private static PriceTable Table(IConfiguration configuration, out IGatewayAuditSink audit)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var sink = Substitute.For<IGatewayAuditSink>();
        services.AddSingleton(sink);
        services.AddPrismGateway(configuration);
        var provider = services.BuildServiceProvider();
        audit = sink;
        return provider.GetRequiredService<PriceTable>();
    }

    [Fact]
    public void A_table_binds_from_configuration_and_the_currency_is_stated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Prism:Gateway:Currency"] = "EUR", ["Prism:Gateway:Prices:c/m:InputPerMillion"] = "3", ["Prism:Gateway:Prices:c/m:OutputPerMillion"] = "15",
        }).Build();
        var table = Table(configuration, out _).Current;
        table.Currency.Should().Be("EUR");
        table.Find(new ModelRef("c", "m"))!.OutputPerMillion.Should().Be(15);
        table.Find(new ModelRef("c", "m"))!.CachedInputPerMillion.Should().Be(3, "a missing cached price falls back to the input price");
    }

    [Fact]
    public void A_change_is_seen_by_the_next_call_and_is_audited_and_an_invalid_reload_is_rejected_whole()
    {
        var source = new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = new Dictionary<string, string?> { ["Prism:Gateway:Prices:c/m:InputPerMillion"] = "1" } };
        var configuration = new ConfigurationBuilder().Add(source).Build();
        var prices = Table(configuration, out var audit);
        var before = prices.Current.Version;
        configuration["Prism:Gateway:Prices:c/m:InputPerMillion"] = "2";
        configuration.Reload();
        prices.Current.Find(new ModelRef("c", "m"))!.InputPerMillion.Should().Be(2);
        prices.Current.Version.Should().NotBe(before);
        audit.Received().WriteAsync(Arg.Is<GatewayAuditRecord>(r => r.Action == "prices.change" && r.Tenant == "$system" && r.Details["old_version"] == before), Arg.Any<CancellationToken>());
        configuration["Prism:Gateway:Prices:c/m:InputPerMillion"] = "-5";
        configuration.Reload();
        prices.Current.Find(new ModelRef("c", "m"))!.InputPerMillion.Should().Be(2, "the table in effect stays");
    }
}

[Trait("Category", "Unit")]
public sealed class CostTests
{
    private static readonly ModelPrice Price = new(3m, 15m, 0.3m, 3.75m, 2m);

    [Fact]
    public void Each_of_the_four_counts_at_its_own_price_and_cached_input_is_not_charged_twice()
    {
        // 1,000,000 input of which 200,000 cached and 100,000 written; 500,000 output.
        CostCalculator.Compute(Price, 1_000_000, 200_000, 100_000, 500_000).Should().Be(700_000 * 3m / 1e6m + 200_000 * 0.3m / 1e6m + 100_000 * 3.75m / 1e6m + 500_000 * 15m / 1e6m);
        CostCalculator.Compute(Price, 0, 0, 0, 0, units: 500).Should().Be(1m);
    }

    [Fact]
    public void Rounding_is_exact_in_decimal()
    {
        Gen.Select(Gen.Long[0, 10_000_000], Gen.Long[0, 10_000_000]).Sample((input, output) =>
        {
            var reference = Math.Round((input * 3m + output * 15m) / 1_000_000m, 6, MidpointRounding.ToEven);
            return CostCalculator.Compute(Price, input, 0, 0, output) == reference;
        });
    }

    [Fact]
    public void A_model_with_no_price_has_a_null_cost() => CostCalculator.Compute(null, 100, 0, 0, 100).Should().BeNull();

    [Fact]
    public void A_sum_leaves_unknown_costs_out_and_counts_them()
    {
        UsageRecord R(decimal? cost) => new()
        {
            Id = Guid.NewGuid().ToString(), Tenant = "t", Kind = ModelKind.Chat, Connection = "c", Provider = "p", Model = "m", Cost = cost, Currency = cost is null ? null : "USD",
            Outcome = UsageOutcome.Succeeded, Attempts = 1, Duration = TimeSpan.Zero, OccurredAt = DateTimeOffset.UnixEpoch, Feature = "f", Lane = ModelLane.Interactive,
        };
        var sums = UsageAggregation.Sum([R(1m), R(2m), R(null)], [UsageDimension.Model]);
        var priced = sums.Single(s => s.Currency == "USD");
        priced.Cost.Should().Be(3m);
        sums.Sum(s => s.UnpricedCalls).Should().Be(1);
        sums.Single(s => s.Currency is null).Cost.Should().BeNull();
    }
}

[Trait("Category", "Unit")]
public sealed class PriceVersionTests
{
    [Fact]
    public void The_version_is_stable_for_an_unchanged_table_and_any_change_of_a_price_changes_it()
    {
        var a = new Dictionary<string, ModelPrice> { ["c/m"] = new(1, 2, 1, 1, 0), ["c/n"] = new(3, 4, 3, 3, 0) };
        var b = new Dictionary<string, ModelPrice> { ["c/n"] = new(3, 4, 3, 3, 0), ["c/m"] = new(1, 2, 1, 1, 0) };
        PriceTableSnapshot.ComputeVersion("USD", a).Should().Be(PriceTableSnapshot.ComputeVersion("USD", b)).And.HaveLength(16);
        PriceTableSnapshot.ComputeVersion("USD", a).Should().MatchRegex("^[0-9a-f]{16}$", "the canonical form hashes the same in every process: no per-process seed is involved");
        b["c/m"] = new(1, 2.0000001m, 1, 1, 0);
        PriceTableSnapshot.ComputeVersion("USD", a).Should().NotBe(PriceTableSnapshot.ComputeVersion("USD", b));
        PriceTableSnapshot.ComputeVersion("EUR", a).Should().NotBe(PriceTableSnapshot.ComputeVersion("USD", a));
    }

    [Fact]
    public async Task A_record_keeps_the_version_in_effect_when_its_call_ended()
    {
        await using var host = await GatewayTestHost.Create().WithPrices("scripted/chat-1", 1, 1).WithModel("chat-1", ScriptedResponse.WithText("x")).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        (await host.RecordsAsync()).Single().PriceVersion.Should().Be(host.Services.GetRequiredService<PriceTable>().Current.Version);
    }
}

[Trait("Category", "Component")]
public sealed class UsageRecorderTests
{
    private static UsageRecord Record(string tenant, DateTimeOffset at, long tokens = 10) => new()
    {
        Id = Guid.CreateVersion7(at).ToString(), Tenant = tenant, Kind = ModelKind.Chat, Connection = "c", Provider = "p", Model = "m", InputTokens = tokens,
        Outcome = UsageOutcome.Succeeded, Attempts = 1, Duration = TimeSpan.FromMilliseconds(5), OccurredAt = at, Feature = "f", Lane = ModelLane.Interactive,
    };

    [Fact]
    public async Task A_record_is_flushed_by_size_and_by_age()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Usage:BatchSize", "3").BuildAsync();
        var recorder = host.Services.GetRequiredService<IUsageRecorder>();
        for (var i = 0; i < 3; i++)
        {
            await recorder.RecordAsync(Record("t1", host.Time.GetUtcNow()), default);
        }

        await WaitUntil(async () => (await host.Ledger.QueryAsync("t1", Query(), default)).Records.Count == 3);
        await recorder.RecordAsync(Record("t1", host.Time.GetUtcNow()), default);
        await Task.Delay(50);
        (await host.Ledger.QueryAsync("t1", Query(), default)).Records.Should().HaveCount(3, "one record waits for its age");
        host.Time.Advance(TimeSpan.FromSeconds(3));
        await WaitUntil(async () => (await host.Ledger.QueryAsync("t1", Query(), default)).Records.Count == 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_pending_amount_outlives_its_commit_without_a_quota_gate_and_with_one_only_until_the_next_counter_read(bool quotas)
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Quotas:Enabled", quotas ? "true" : "false")
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        var recorder = host.Services.GetRequiredService<ChannelUsageRecorder>();
        for (var i = 0; i < 300; i++)
        {
            await recorder.RecordAsync(Record("direct", host.Time.GetUtcNow()), default); // a caller of IUsageRecorder outside any gateway call
        }

        var chat = await host.ChatAsync("chat-1");
        for (var i = 0; i < 50; i++)
        {
            await chat.GetResponseAsync("x");
        }

        await host.FlushAsync();
        if (quotas)
        {
            host.Time.Advance(TimeSpan.FromSeconds(10)); // past MaxStaleness: the next call reads the counters and acknowledges what was committed
            await chat.GetResponseAsync("x");
            await host.FlushAsync();
            host.Time.Advance(TimeSpan.FromSeconds(10));
            await chat.GetResponseAsync("x");
        }

        recorder.PendingCount.Should().BeLessThanOrEqualTo(quotas ? 1 : 0, "a committed record is not held for a gate that will never acknowledge it");
    }

    [Fact]
    public async Task A_full_channel_delays_a_call_by_at_most_the_maximum_wait_then_drops_and_counts()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Usage:Capacity", "1").WithSetting("Usage:BatchSize", "100").WithoutStarting().BuildAsync();
        var recorder = host.Services.GetRequiredService<IUsageRecorder>();
        (await recorder.RecordAsync(Record("t1", host.Time.GetUtcNow()), default)).Should().BeTrue();
        var second = recorder.RecordAsync(Record("t1", host.Time.GetUtcNow()), default).AsTask();
        await Task.Delay(20);
        second.IsCompleted.Should().BeFalse("the call waits for room, for at most MaxWait");
        host.Time.Advance(TimeSpan.FromMilliseconds(60));
        (await second).Should().BeFalse("the record is dropped and counted");
    }

    [Fact]
    public async Task A_ledger_that_throws_fails_no_call_and_a_failed_append_is_retried_and_then_dropped()
    {
        var ledger = new FailingLedger(failures: int.MaxValue);
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("ok"))
            .WithServices(s => s.AddSingleton<IUsageLedger>(ledger)).BuildAsync();
        (await (await host.ChatAsync("chat-1")).GetResponseAsync("x")).Text.Should().Be("ok");
        var flush = host.FlushAsync();
        await host.Time.Drive(flush, TimeSpan.FromSeconds(5));
        ledger.Attempts.Should().Be(5, "AppendRetries tries");
        await host.Services.GetRequiredService<ChannelUsageRecorder>().DrainSinksAsync(CancellationToken.None);
        host.Sink.Records.Should().NotBeEmpty("the batch still reaches the sinks when the ledger fails");
    }

    [Fact]
    public async Task One_tenants_slow_append_does_not_hold_anothers()
    {
        var ledger = new FailingLedger(failures: 0) { StallTenant = "slow" };
        await using var host = await GatewayTestHost.Create().WithServices(s => s.AddSingleton<IUsageLedger>(ledger)).BuildAsync();
        var recorder = host.Services.GetRequiredService<ChannelUsageRecorder>();
        await recorder.RecordAsync(Record("slow", host.Time.GetUtcNow()), default);
        await recorder.RecordAsync(Record("fast", host.Time.GetUtcNow()), default);
        await recorder.ProcessAsync(drainAll: true, default);
        await WaitUntil(() => Task.FromResult(ledger.Appended.Contains("fast")));
        ledger.Appended.Should().NotContain("slow");
        ledger.Release();
    }

    [Fact]
    public async Task The_recorder_never_throws_into_a_call()
    {
        await using var host = await GatewayTestHost.Create().BuildAsync();
        var recorder = host.Services.GetRequiredService<IUsageRecorder>();
        (await recorder.RecordAsync(null!, default)).Should().BeFalse();
    }

    private static UsageQuery Query() => new(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue });

    internal static async Task WaitUntil(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The condition did not become true.");
    }

    internal sealed class FailingLedger(int failures) : IUsageLedger
    {
        private readonly TaskCompletionSource _stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts;
        public string? StallTenant { get; init; }
        public System.Collections.Concurrent.ConcurrentBag<string> Appended { get; } = [];
        public void Release() => _stall.TrySetResult();

        public async ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Attempts) <= failures)
            {
                throw new InvalidOperationException("the database is down");
            }

            if (tenant == StallTenant)
            {
                await _stall.Task;
            }

            Appended.Add(tenant);
            return new AppendResult(records.Count, 0);
        }

        public ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct) => ValueTask.FromResult(new UsagePage([], null));
        public ValueTask<IReadOnlyList<UsageSum>> SumAsync(string tenant, UsageSumQuery query, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<UsageSum>>([]);
        public ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct) => ValueTask.FromResult(0L);
        public ValueTask<UsageRemoval> PurgeAsync(string tenant, DateTimeOffset recordsBefore, DateOnly dailyBefore, CancellationToken ct) => ValueTask.FromResult(default(UsageRemoval));
        public ValueTask<UsageRemoval> DeleteTenantAsync(string tenant, CancellationToken ct) => ValueTask.FromResult(default(UsageRemoval));
        public ValueTask ExportTenantAsync(string tenant, TenantExportWriter writer, CancellationToken ct) => ValueTask.CompletedTask;
    }
}

[Trait("Category", "Component")]
public sealed class UsageLossTests
{
    [Fact]
    public async Task An_ordered_shutdown_flushes_everything_that_waits()
    {
        var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).WithSetting("Usage:BatchSize", "1000").BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        for (var i = 0; i < 25; i++)
        {
            await chat.GetResponseAsync("x");
        }

        var ledger = host.Ledger;
        await host.StopAsync();
        (await ledger.QueryAsync("tenant-a", new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }) { PageSize = 1000 }, default)).Records.Should().HaveCount(25);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_shutdown_past_its_timeout_counts_what_it_lost()
    {
        var ledger = new UsageRecorderTests.FailingLedger(failures: 0) { StallTenant = "tenant-a" };
        var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true })
            .WithServices(s => s.AddSingleton<IUsageLedger>(ledger)).WithSetting("Usage:ShutdownTimeout", "00:00:01").BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        var stop = host.StopAsync();
        await host.Time.Drive(stop, TimeSpan.FromSeconds(1));
        ledger.Appended.Should().BeEmpty();
        ledger.Release();
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_stop_without_warning_loses_only_records_younger_than_the_flush_interval()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        await chat.GetResponseAsync("old");
        await UsageRecorderTests.WaitUntil(async () =>
        {
            host.Time.Advance(TimeSpan.FromSeconds(1)); // past the 2 s flush interval the old record is flushed by age
            return (await host.Ledger.QueryAsync("tenant-a", new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }), default)).Records.Count == 1;
        });
        await chat.GetResponseAsync("young");
        // A process kill now: the ledger holds the old record; only the young one, younger than the interval, is lost.
        (await host.Ledger.QueryAsync("tenant-a", new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }), default)).Records.Should().HaveCount(1);
        host.Services.GetRequiredService<ChannelUsageRecorder>().Waiting.Should().Be(1);
    }
}
