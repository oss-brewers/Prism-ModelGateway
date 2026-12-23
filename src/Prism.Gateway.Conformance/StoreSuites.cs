using System.Collections.Concurrent;
using AwesomeAssertions;
using Prism.Gateway.Hosting;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;
using Xunit;

namespace Prism.Gateway.Conformance;

/// <summary>The stores of one adapter, which work on the same counters.</summary>
/// <param name="Ledger">The ledger.</param>
/// <param name="Quotas">The quota store.</param>
/// <param name="Settings">The settings store.</param>
/// <param name="Changes">The change notification, where the adapter has one.</param>
public sealed record StoreSet(IUsageLedger Ledger, IQuotaStore Quotas, ITenantSettingsStore Settings, ITenantSettingsChanges? Changes = null);

/// <summary>An export writer that keeps its files in memory, for the suites.</summary>
public sealed class MemoryExportWriter : TenantExportWriter
{
    /// <summary>The files, by name.</summary>
    public ConcurrentDictionary<string, MemoryStream> Files { get; } = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public override ValueTask<Stream> OpenFileAsync(string name, CancellationToken ct) => ValueTask.FromResult<Stream>(Files.GetOrAdd(name, _ => new KeepOpenStream()));

    /// <summary>The lines of a file.</summary>
    /// <param name="name">The file.</param>
    /// <returns>Its lines.</returns>
    public IReadOnlyList<string> Lines(string name) =>
        Files.TryGetValue(name, out var stream) ? System.Text.Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];

    private sealed class KeepOpenStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            // kept readable after the writer closes it
        }
    }
}

/// <summary>Builds usage records for the suites.</summary>
public static class StoreFixtures
{
    /// <summary>A fresh tenant identifier, so suites can share one database.</summary>
    /// <param name="prefix">A readable prefix.</param>
    /// <returns>The identifier.</returns>
    public static string Tenant(string prefix = "tck") => $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(40, prefix.Length + 33)];

    /// <summary>A record of a tenant at an instant.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="at">When the call ended.</param>
    /// <param name="input">Input tokens.</param>
    /// <param name="output">Output tokens.</param>
    /// <param name="cost">The cost, or null.</param>
    /// <param name="feature">The feature.</param>
    /// <param name="tags">The tags.</param>
    /// <returns>The record.</returns>
    public static UsageRecord Record(string tenant, DateTimeOffset at, long input = 100, long output = 50, decimal? cost = 0.01m, string feature = "tck.feature", ModelCallTags? tags = null) => new()
    {
        Id = Guid.CreateVersion7(at).ToString(), Tenant = tenant, Kind = ModelKind.Chat, Connection = "conn", Provider = "prov", Model = "model-a",
        InputTokens = input, OutputTokens = output, CachedInputTokens = 10, CacheWriteTokens = 5, ReasoningTokens = 3, Units = 0,
        Cost = cost, Currency = cost is null ? null : "USD", PriceVersion = "pv1", Outcome = UsageOutcome.Succeeded, ErrorCode = null, Attempts = 2,
        Duration = TimeSpan.FromMilliseconds(1234), OccurredAt = at, Feature = feature, Lane = ModelLane.Background, Tags = tags ?? ModelCallTags.None, TraceId = "0123456789abcdef0123456789abcdef",
    };

    /// <summary>A filter that matches every record.</summary>
    public static UsageFilter All => new() { From = DateTimeOffset.UnixEpoch, To = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero) };

    /// <summary>The instant the suites write at: whole milliseconds, so every store keeps it exactly.</summary>
    public static DateTimeOffset Now { get; } = new(2027, 3, 15, 12, 30, 45, 123, TimeSpan.Zero);
}

/// <summary><c>TCK-GATEWAY-STORE</c> for an implementation of <see cref="IUsageLedger"/> and <see cref="IQuotaStore"/> (design 10, section 7.4).</summary>
public abstract class StoreConformance
{
    /// <summary>Makes the stores under test.</summary>
    /// <returns>The stores.</returns>
    protected abstract ValueTask<StoreSet> CreateStoresAsync();

    private static UsageQuery Page(int size = 100, string? cursor = null) => new(StoreFixtures.All) { PageSize = size, Cursor = cursor };

    /// <summary>An appended batch is read back with every field.</summary>
    [Fact]
    public async Task An_appended_batch_is_read_back_with_every_field()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var record = StoreFixtures.Record(tenant, StoreFixtures.Now, tags: new ModelCallTags { RunId = "r1", SessionId = "s1", UserId = "u1", Agent = "a1", Step = 4, ResourceId = "res", Extra = new Dictionary<string, string> { ["k"] = "v" } });
        (await stores.Ledger.AppendAsync(tenant, [record], default)).Should().Be(new AppendResult(1, 0));
        var read = (await stores.Ledger.QueryAsync(tenant, Page(), default)).Records.Should().ContainSingle().Which;
        read.Should().BeEquivalentTo(record);
    }

    /// <summary>A record appended twice is counted once, and the result says so.</summary>
    [Fact]
    public async Task A_record_appended_twice_is_counted_once()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var record = StoreFixtures.Record(tenant, StoreFixtures.Now);
        await stores.Ledger.AppendAsync(tenant, [record], default);
        (await stores.Ledger.AppendAsync(tenant, [record], default)).Should().Be(new AppendResult(0, 1));
        (await stores.Quotas.GetUsageAsync(tenant, StoreFixtures.Now, default)).Used(QuotaKind.TokensPerDay).Should().Be(150);
        (await stores.Ledger.QueryAsync(tenant, Page(), default)).Records.Should().ContainSingle();
    }

    /// <summary>An append adds to the four quota counters in the same transaction; an unknown cost adds nothing to cost.</summary>
    [Fact]
    public async Task An_append_adds_to_the_four_quota_counters()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now, cost: 0.25m), StoreFixtures.Record(tenant, StoreFixtures.Now.AddMinutes(1), cost: null)], default);
        var snapshot = await stores.Quotas.GetUsageAsync(tenant, StoreFixtures.Now, default);
        (snapshot.Used(QuotaKind.TokensPerDay), snapshot.Used(QuotaKind.TokensPerMonth), snapshot.Used(QuotaKind.CostPerDay), snapshot.Used(QuotaKind.CostPerMonth))
            .Should().Be((300m, 300m, 0.25m, 0.25m));
    }

    /// <summary>A failed append changes neither records nor counters.</summary>
    [Fact]
    public async Task A_failed_append_changes_neither_records_nor_counters()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var other = StoreFixtures.Tenant();
        await stores.Invoking(s => s.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now), StoreFixtures.Record(other, StoreFixtures.Now)], default).AsTask())
            .Should().ThrowAsync<ArgumentException>();
        (await stores.Ledger.QueryAsync(tenant, Page(), default)).Records.Should().BeEmpty();
        (await stores.Quotas.GetUsageAsync(tenant, StoreFixtures.Now, default)).Used(QuotaKind.TokensPerDay).Should().Be(0);
    }

    /// <summary>Queries by each filter and each tag, and keyset pages that are stable while records arrive.</summary>
    [Fact]
    public async Task Queries_by_each_filter_and_keyset_pages_are_stable_while_records_arrive()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var records = Enumerable.Range(0, 7).Select(i => StoreFixtures.Record(tenant, StoreFixtures.Now.AddSeconds(i), feature: i % 2 == 0 ? "even" : "odd",
            tags: new ModelCallTags { RunId = $"run-{i % 3}" })).ToList();
        await stores.Ledger.AppendAsync(tenant, records, default);
        (await stores.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All with { Feature = "even" }), default)).Records.Should().HaveCount(4);
        (await stores.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All with { Tags = new ModelCallTags { RunId = "run-0" } }), default)).Records.Should().HaveCount(3);
        (await stores.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All with { From = StoreFixtures.Now.AddSeconds(5) }), default)).Records.Should().HaveCount(2);
        var first = await stores.Ledger.QueryAsync(tenant, Page(3), default);
        first.Records.Select(r => r.OccurredAt).Should().BeInDescendingOrder();
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now.AddSeconds(100))], default);
        var second = await stores.Ledger.QueryAsync(tenant, Page(3, first.NextCursor), default);
        var third = await stores.Ledger.QueryAsync(tenant, Page(3, second.NextCursor), default);
        first.Records.Concat(second.Records).Concat(third.Records).Select(r => r.Id).Should().BeEquivalentTo(records.Select(r => r.Id), "a page is stable while records arrive");
    }

    /// <summary>Sums by each dimension; a sum of costs leaves unknown costs out and counts them.</summary>
    [Fact]
    public async Task Sums_leave_unknown_costs_out_and_count_them()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now, cost: 1m), StoreFixtures.Record(tenant, StoreFixtures.Now.AddSeconds(1), cost: 2m),
            StoreFixtures.Record(tenant, StoreFixtures.Now.AddSeconds(2), cost: null, feature: "other")], default);
        var byFeature = await stores.Ledger.SumAsync(tenant, new UsageSumQuery(StoreFixtures.All, [UsageDimension.Feature]), default);
        byFeature.Single(s => s.Group[UsageDimension.Feature] == "tck.feature").Cost.Should().Be(3m);
        var unpriced = byFeature.Single(s => s.Group[UsageDimension.Feature] == "other");
        (unpriced.Cost, unpriced.UnpricedCalls).Should().Be((null, 1L));
        var total = await stores.Ledger.SumAsync(tenant, new UsageSumQuery(StoreFixtures.All, []), default);
        total.Sum(s => s.Calls).Should().Be(3);
        total.Sum(s => s.InputTokens).Should().Be(300);
        (await stores.Ledger.SumAsync(tenant, new UsageSumQuery(StoreFixtures.All, [UsageDimension.Day, UsageDimension.Model]), default)).Should().NotBeEmpty();
    }

    /// <summary>Forgetting clears the three tags and leaves counts and sums unchanged.</summary>
    [Fact]
    public async Task RemoveTags_clears_the_tags_and_leaves_counts_and_sums_unchanged()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now, tags: new ModelCallTags { SessionId = "s-1", UserId = "u-1", RunId = "r", Agent = "keep" }),
            StoreFixtures.Record(tenant, StoreFixtures.Now.AddSeconds(1), tags: new ModelCallTags { SessionId = "s-2" })], default);
        (await stores.Ledger.RemoveTagsAsync(tenant, new UsageTagFilter { SessionId = "s-1" }, default)).Should().Be(1);
        (await stores.Ledger.RemoveTagsAsync(tenant, new UsageTagFilter { SessionId = "s-1" }, default)).Should().Be(0, "a second call changes nothing");
        var records = (await stores.Ledger.QueryAsync(tenant, Page(), default)).Records;
        var forgotten = records.Single(r => r.Tags.Agent == "keep");
        (forgotten.Tags.SessionId, forgotten.Tags.UserId, forgotten.Tags.RunId, forgotten.TraceId).Should().Be((null, null, null, null));
        forgotten.InputTokens.Should().Be(100);
        (await stores.Quotas.GetUsageAsync(tenant, StoreFixtures.Now, default)).Used(QuotaKind.TokensPerDay).Should().Be(300);
    }

    /// <summary>Purge removes what is older and nothing else.</summary>
    [Fact]
    public async Task Purge_removes_what_is_older_and_nothing_else()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now.AddDays(-40)), StoreFixtures.Record(tenant, StoreFixtures.Now)], default);
        var removed = await stores.Ledger.PurgeAsync(tenant, StoreFixtures.Now.AddDays(-35), DateOnly.FromDateTime(StoreFixtures.Now.AddYears(-3).UtcDateTime), default);
        removed.Records.Should().Be(1);
        (await stores.Ledger.QueryAsync(tenant, Page(), default)).Records.Should().ContainSingle().Which.OccurredAt.Should().Be(StoreFixtures.Now);
    }

    /// <summary>DeleteTenant removes the tenant's records and counters, and export writes its files.</summary>
    [Fact]
    public async Task DeleteTenant_and_ExportTenant()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now), StoreFixtures.Record(tenant, StoreFixtures.Now.AddSeconds(1))], default);
        var writer = new MemoryExportWriter();
        await stores.Ledger.ExportTenantAsync(tenant, writer, default);
        writer.Lines("usage_records.ndjson").Should().HaveCount(2);
        writer.Files.Keys.Should().Contain(["usage_records.ndjson", "usage_daily.ndjson", "quota_usage.ndjson"]);
        var removal = await stores.Ledger.DeleteTenantAsync(tenant, default);
        removal.Records.Should().Be(2);
        removal.Counters.Should().BeGreaterThan(0);
        (await stores.Ledger.QueryAsync(tenant, Page(), default)).Records.Should().BeEmpty();
        (await stores.Quotas.GetUsageAsync(tenant, StoreFixtures.Now, default)).Used(QuotaKind.TokensPerDay).Should().Be(0);
    }

    /// <summary>Limits are set and read; no assignment is null; <see cref="TenantQuotas.None"/> removes them.</summary>
    [Fact]
    public async Task Limits_are_set_and_read_and_no_assignment_is_null()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        (await stores.Quotas.GetLimitsAsync(tenant, default)).Should().BeNull();
        await stores.Quotas.SetLimitsAsync(tenant, new TenantQuotas { TokensPerDay = 1000, CostPerMonth = 12.5m }, "op", default);
        (await stores.Quotas.GetLimitsAsync(tenant, default)).Should().Be(new TenantQuotas { TokensPerDay = 1000, CostPerMonth = 12.5m });
        (await stores.Quotas.GetUsageAsync(tenant, StoreFixtures.Now, default)).Limits.TokensPerDay.Should().Be(1000);
        await stores.Quotas.SetLimitsAsync(tenant, TenantQuotas.None, "op", default);
        (await stores.Quotas.GetLimitsAsync(tenant, default)).Should().BeNull();
    }

    /// <summary>Counters are per kind and period in UTC; a new day and a new month start at zero.</summary>
    [Fact]
    public async Task Counters_are_per_kind_and_period_and_a_new_day_and_month_start_at_zero()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var lastOfMonth = new DateTimeOffset(2027, 3, 31, 23, 59, 0, TimeSpan.Zero);
        await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, lastOfMonth)], default);
        var next = await stores.Quotas.GetUsageAsync(tenant, lastOfMonth.AddMinutes(2), default);
        (next.Used(QuotaKind.TokensPerDay), next.Used(QuotaKind.TokensPerMonth)).Should().Be((0m, 0m));
        var same = await stores.Quotas.GetUsageAsync(tenant, lastOfMonth, default);
        same.Counters.Single(c => c.Kind == QuotaKind.TokensPerMonth).PeriodStart.Should().Be(new DateOnly(2027, 3, 1));
        same.Counters.Single(c => c.Kind == QuotaKind.TokensPerDay).PeriodStart.Should().Be(new DateOnly(2027, 3, 31));
    }

    /// <summary>The warning mark succeeds once for a tenant, a kind and a period, under concurrency.</summary>
    [Fact]
    public async Task MarkWarned_succeeds_once_under_concurrency()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => stores.Quotas.MarkWarnedAsync(tenant, QuotaKind.TokensPerDay, new DateOnly(2027, 3, 15), StoreFixtures.Now, default).AsTask()));
        results.Count(r => r).Should().Be(1);
    }

    /// <summary>Settings versions start at 1 and rise by 1; a stale write is refused; an old version can be read; versions are listed newest first;
    /// a change is announced.</summary>
    [Fact]
    public async Task Settings_versions_rise_by_one_and_a_stale_write_is_refused()
    {
        var stores = await CreateStoresAsync();
        var tenant = StoreFixtures.Tenant();
        var announced = new ConcurrentBag<string>();
        using var subscription = stores.Changes?.Subscribe(announced.Add);
        if (stores.Changes is not null)
        {
            // A source may start listening after Subscribe returns, and a change made before it listens is not announced (the settings cache's
            // expiry covers that). Wait until a probe tenant's change is heard, so that the announcement checked below is not lost to that start.
            var probe = StoreFixtures.Tenant("probe");
            for (var i = 0; i < 100 && !announced.Contains(probe); i++)
            {
                await stores.Settings.UpdateAsync(probe, TenantModelSettings.Empty, i, "probe", default);
                for (var j = 0; j < 5 && !announced.Contains(probe); j++)
                {
                    await Task.Delay(20);
                }
            }

            announced.Should().Contain(probe, "the source announces a change once it listens");
        }

        (await stores.Settings.GetAsync(tenant, null, default)).Should().BeNull();
        (await stores.Settings.UpdateAsync(tenant, new TenantModelSettings { CaptureContent = true }, 0, "a", default)).Version.Should().Be(1);
        (await stores.Settings.UpdateAsync(tenant, new TenantModelSettings { RetentionDays = 40, PermittedModels = ["c/*"] }, 1, "b", default)).Version.Should().Be(2);
        (await stores.Settings.Invoking(s => s.UpdateAsync(tenant, TenantModelSettings.Empty, 1, "c", default).AsTask()).Should().ThrowAsync<GatewayConfigurationException>())
            .Which.Code.Should().Be(GatewayErrorCodes.SettingsVersionConflict);
        (await stores.Settings.GetAsync(tenant, 1, default))!.Settings.CaptureContent.Should().BeTrue();
        var current = (await stores.Settings.GetAsync(tenant, null, default))!;
        (current.Version, current.ChangedBy, current.Settings.RetentionDays).Should().Be((2, "b", 40));
        current.Settings.PermittedModels.Should().Equal("c/*");
        (await stores.Settings.ListVersionsAsync(tenant, 10, default)).Select(v => v.Version).Should().Equal(2, 1);
        if (stores.Changes is not null)
        {
            for (var i = 0; i < 500 && !announced.Contains(tenant); i++)
            {
                await Task.Delay(20);
            }

            announced.Should().Contain(tenant);
        }

        (await stores.Settings.DeleteAsync(tenant, default)).Should().Be(2);
    }

    /// <summary>Every operation needs a tenant, and cancellation is honoured.</summary>
    [Fact]
    public async Task Every_operation_needs_a_tenant_and_cancellation_is_honoured()
    {
        var stores = await CreateStoresAsync();
        await stores.Invoking(s => s.Ledger.QueryAsync("", Page(), default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await stores.Invoking(s => s.Quotas.GetUsageAsync("", StoreFixtures.Now, default).AsTask()).Should().ThrowAsync<ArgumentException>();
        await stores.Invoking(s => s.Settings.GetAsync("", null, default).AsTask()).Should().ThrowAsync<ArgumentException>();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await stores.Invoking(s => s.Ledger.QueryAsync(StoreFixtures.Tenant(), Page(), cts.Token).AsTask()).Should().ThrowAsync<OperationCanceledException>();
    }
}

/// <summary><c>TCK-GATEWAY-TENANCY</c> through the interfaces (design 10, section 7.5): with tenant A's argument and tenant B's identifiers, every read
/// finds nothing, every write changes nothing, and the answer does not differ from that for an identifier that does not exist.</summary>
public abstract class TenancyConformance
{
    /// <summary>Makes the stores under test.</summary>
    /// <returns>The stores.</returns>
    protected abstract ValueTask<StoreSet> CreateStoresAsync();

    /// <summary>Two tenants with data of the same shape in every store.</summary>
    protected static async Task<(string A, string B, UsageRecord BRecord)> SeedAsync(StoreSet stores)
    {
        var seed = await TwoTenantSeed.SeedAsync(stores);
        return (seed.TenantA, seed.TenantB, seed.RecordOfB);
    }

    /// <summary>Every read with A's argument returns A's data only, whatever filter or identifier of B is used.</summary>
    [Fact]
    public async Task Reads_with_tenant_As_argument_return_nothing_of_tenant_B()
    {
        var stores = await CreateStoresAsync();
        var (a, b, bRecord) = await SeedAsync(stores);
        var page = await stores.Ledger.QueryAsync(a, new UsageQuery(StoreFixtures.All), default);
        page.Records.Should().OnlyContain(r => r.Tenant == a).And.NotContain(r => r.Id == bRecord.Id);
        (await stores.Ledger.QueryAsync(a, new UsageQuery(StoreFixtures.All with { From = bRecord.OccurredAt, To = bRecord.OccurredAt.AddTicks(1) }), default))
            .Records.Should().OnlyContain(r => r.Tenant == a);
        (await stores.Ledger.SumAsync(a, new UsageSumQuery(StoreFixtures.All, []), default)).Sum(s => s.Calls).Should().Be(1);
        (await stores.Quotas.GetLimitsAsync(a, default))!.TokensPerDay.Should().Be(111);
        (await stores.Settings.GetAsync(a, null, default))!.Settings.RetentionDays.Should().Be(40);
        _ = b;
    }

    /// <summary>Every write with A's argument changes nothing of B.</summary>
    [Fact]
    public async Task Writes_with_tenant_As_argument_change_nothing_of_tenant_B()
    {
        var stores = await CreateStoresAsync();
        var (a, b, _) = await SeedAsync(stores);
        await stores.Ledger.RemoveTagsAsync(a, new UsageTagFilter { SessionId = "shared-session" }, default);
        await stores.Ledger.PurgeAsync(a, new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero), DateOnly.MaxValue, default);
        await stores.Ledger.DeleteTenantAsync(a, default);
        await stores.Quotas.SetLimitsAsync(a, TenantQuotas.None, "attacker", default);
        await stores.Settings.DeleteAsync(a, default);
        var bRecords = (await stores.Ledger.QueryAsync(b, new UsageQuery(StoreFixtures.All), default)).Records;
        bRecords.Should().ContainSingle().Which.Tags.SessionId.Should().Be("shared-session");
        (await stores.Quotas.GetLimitsAsync(b, default))!.TokensPerDay.Should().Be(222);
        (await stores.Settings.GetAsync(b, null, default))!.Version.Should().Be(1);
        (await stores.Quotas.GetUsageAsync(b, StoreFixtures.Now, default)).Used(QuotaKind.TokensPerDay).Should().Be(150);
    }

    /// <summary>An append that names B in a call that names A is refused, and nothing is written.</summary>
    [Fact]
    public async Task An_append_naming_tenant_B_in_a_call_for_tenant_A_is_refused()
    {
        var stores = await CreateStoresAsync();
        var (a, b, _) = await SeedAsync(stores);
        await stores.Invoking(s => s.Ledger.AppendAsync(a, [StoreFixtures.Record(b, StoreFixtures.Now.AddMinutes(5))], default).AsTask()).Should().ThrowAsync<ArgumentException>();
        (await stores.Ledger.QueryAsync(b, new UsageQuery(StoreFixtures.All), default)).Records.Should().ContainSingle();
    }

    /// <summary>The answer for another tenant's identifier does not differ from that for one that does not exist.</summary>
    [Fact]
    public async Task The_answer_for_another_tenants_identifier_equals_that_for_one_that_does_not_exist()
    {
        var stores = await CreateStoresAsync();
        var (a, _, bRecord) = await SeedAsync(stores);
        var guessed = await stores.Ledger.QueryAsync(a, new UsageQuery(StoreFixtures.All with { Tags = new ModelCallTags { RunId = "guessed-" + bRecord.Id } }), default);
        var real = await stores.Ledger.QueryAsync(a, new UsageQuery(StoreFixtures.All with { Tags = new ModelCallTags { RunId = bRecord.Id } }), default);
        guessed.Records.Count.Should().Be(real.Records.Count).And.Be(0);
        (await stores.Settings.GetAsync(a, 99, default)).Should().BeNull();
    }

    /// <summary>A <see cref="GatewayManagementScope"/> cannot be made but by the authorisation service.</summary>
    [Fact]
    public void A_management_scope_has_no_public_constructor_and_no_public_factory()
    {
        typeof(GatewayManagementScope).GetConstructors().Should().BeEmpty();
        typeof(GatewayManagementScope).GetMethods().Where(m => m.IsStatic && m.ReturnType == typeof(GatewayManagementScope)).Should().BeEmpty();
    }
}

/// <summary>A suite for an <see cref="IConnectionSource"/> (WP-7.2): Prism-RAG's source is proved against this published contract.</summary>
public abstract class ConnectionSourceConformance
{
    /// <summary>Makes the source, holding for tenant A a connection <c>conn-a</c> with a model, a route <c>route-a</c> and a chat default; and for tenant B
    /// a connection <c>conn-b</c>.</summary>
    /// <param name="tenantA">Tenant A.</param>
    /// <param name="tenantB">Tenant B.</param>
    /// <returns>The source, and an action that changes <c>conn-a</c>.</returns>
    protected abstract ValueTask<(IConnectionSource Source, Func<ValueTask> ChangeConnectionA)> CreateSourceAsync(string tenantA, string tenantB);

    /// <summary>A connection is found by name and listed; models, a route and a default; another tenant's connections are never returned; a change has a new version.</summary>
    [Fact]
    public async Task The_source_answers_for_its_tenant_only_and_versions_a_change()
    {
        var (a, b) = (StoreFixtures.Tenant("src-a"), StoreFixtures.Tenant("src-b"));
        var (source, change) = await CreateSourceAsync(a, b);
        var connection = (await source.FindConnectionAsync(a, "conn-a", default)).Should().NotBeNull().And.Subject.As<ConnectionDefinition>();
        (await source.ListConnectionsAsync(a, default)).Select(c => c.Name).Should().Contain("conn-a").And.NotContain("conn-b");
        (await source.FindConnectionAsync(a, "conn-b", default)).Should().BeNull("another tenant's connection is unknown");
        (await source.ListModelsAsync(a, "conn-a", default)).Should().NotBeEmpty();
        (await source.FindRouteAsync(a, "route-a", default)).Should().NotBeNullOrEmpty();
        (await source.FindDefaultAsync(a, ModelKind.Chat, default)).Should().NotBeNull();
        await change();
        (await source.FindConnectionAsync(a, "conn-a", default))!.Version.Should().NotBe(connection.Version);
    }
}
