using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Conformance;
using Prism.Gateway.Storage;
using Prism.Gateway.Stores.PostgreSql;
using Prism.Gateway.Usage;

namespace Prism.Gateway.IntegrationTests;

/// <summary>Sums read from the daily roll-up (design 04, section 7), each on a database of its own so that the span the roll-up covers is the test's.</summary>
[Trait("Category", "Integration")]
public sealed class RollupSumTests(PostgresFixture db)
{
    private static readonly IReadOnlyList<UsageDimension>[] Groupings =
    [
        [], [UsageDimension.Day], [UsageDimension.Feature], [UsageDimension.Model, UsageDimension.Outcome], [UsageDimension.Day, UsageDimension.Kind, UsageDimension.Connection],
    ];

    [Fact]
    public async Task Sums_from_the_roll_up_equal_sums_from_the_records_and_the_roll_up_is_really_read()
    {
        var (owner, app) = await FreshAsync();
        var tenant = StoreFixtures.Tenant("rollup");
        var now = DateTimeOffset.UtcNow;
        var records = Ledger(app, fromRollup: false);
        var hybrid = Ledger(app, fromRollup: true);
        await records.AppendAsync(tenant,
        [
            StoreFixtures.Record(tenant, now.AddDays(-10)),
            StoreFixtures.Record(tenant, now.AddDays(-5), input: 7, output: 3, feature: "other"),
            StoreFixtures.Record(tenant, now.AddDays(-5).AddMinutes(3), cost: null),
            StoreFixtures.Record(tenant, now.AddDays(-3), input: 1_000),
            StoreFixtures.Record(tenant, now.AddHours(-1)),
            StoreFixtures.Record(tenant, now.AddMinutes(-1), output: 9),
        ], default);
        await Rollup(app).RunOnceAsync(TimeSpan.FromDays(30), default);

        await ExpectEqualAsync(records, hybrid, tenant, now);

        // A row that only the roll-up holds shows in the sum, so the roll-up was read and not the records alone.
        await PostgresFixture.ExecuteAsync(owner, $"""
            INSERT INTO prism_gateway.usage_daily SELECT tenant_id, day, kind, connection, provider, model, 'marker', outcome, currency, 1, 1, 0, 0, 0, 0, 0, 0, 0, NULL, now()
            FROM prism_gateway.usage_daily WHERE tenant_id = '{tenant}' LIMIT 1
            """);
        var sums = await hybrid.SumAsync(tenant, new UsageSumQuery(Filter(now.AddDays(-20), now), [UsageDimension.Feature]), default);
        sums.Should().Contain(s => s.Group[UsageDimension.Feature] == "marker");
    }

    [Fact]
    public async Task A_record_the_roll_up_has_not_seen_sends_the_sum_to_the_records()
    {
        var (owner, app) = await FreshAsync();
        var tenant = StoreFixtures.Tenant("late");
        var now = DateTimeOffset.UtcNow;
        var records = Ledger(app, fromRollup: false);
        var hybrid = Ledger(app, fromRollup: true);
        await records.AppendAsync(tenant, [StoreFixtures.Record(tenant, now.AddDays(-4))], default);
        await Rollup(app).RunOnceAsync(TimeSpan.FromDays(30), default);
        var later = new PostgreSqlUsageLedger(Source(app, false), new Shifted(TimeSpan.FromMinutes(5)));
        await later.AppendAsync(tenant, [StoreFixtures.Record(tenant, now.AddDays(-4).AddHours(1), input: 500)], default); // recorded after the roll-up ran
        await PostgresFixture.ExecuteAsync(owner, $"UPDATE prism_gateway.usage_daily SET input_tokens = input_tokens + 1000000 WHERE tenant_id = '{tenant}'");

        await ExpectEqualAsync(records, hybrid, tenant, now);
    }

    [Fact]
    public async Task Before_the_first_roll_up_of_a_database_every_sum_reads_the_records()
    {
        var (_, app) = await FreshAsync();
        var tenant = StoreFixtures.Tenant("norollup");
        var now = DateTimeOffset.UtcNow;
        await Ledger(app, fromRollup: false).AppendAsync(tenant, [StoreFixtures.Record(tenant, now.AddDays(-6)), StoreFixtures.Record(tenant, now.AddDays(-2))], default);

        var sums = await Ledger(app, fromRollup: true).SumAsync(tenant, new UsageSumQuery(Filter(now.AddDays(-30), now), []), default);

        sums.Should().ContainSingle().Which.Calls.Should().Be(2);
    }

    private static async Task ExpectEqualAsync(PostgreSqlUsageLedger records, PostgreSqlUsageLedger hybrid, string tenant, DateTimeOffset now)
    {
        foreach (var filter in new[] { Filter(now.AddDays(-20), now.AddDays(1)), Filter(now.AddDays(-7).AddHours(3), now), Filter(now.AddDays(-6), now.AddDays(-2)) })
        {
            foreach (var groupBy in Groupings)
            {
                var query = new UsageSumQuery(filter, groupBy);
                var expected = await records.SumAsync(tenant, query, default);
                (await hybrid.SumAsync(tenant, query, default)).Should().BeEquivalentTo(expected, $"grouped by [{string.Join(", ", groupBy)}] from {filter.From:u} to {filter.To:u}");
            }
        }
    }

    private static UsageFilter Filter(DateTimeOffset from, DateTimeOffset to) => new() { From = from, To = to };

    private static PostgreSqlUsageLedger Ledger(string app, bool fromRollup) =>
        new(Source(app, fromRollup), TimeProvider.System);

    // Runs past the commit slack of the records the test has just written.
    private static UsageRollupService Rollup(string app) => new(Source(app, true), new Shifted(TimeSpan.FromMinutes(2)), NullLogger<UsageRollupService>.Instance);

    private sealed class Shifted(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    private static GatewayDataSource Source(string app, bool fromRollup) =>
        new(NpgsqlDataSource.Create(app), Options.Create(new PostgreSqlStoreOptions { AllowInsecureTransport = true, SumsFromRollup = fromRollup }));

    private async Task<(string Owner, string App)> FreshAsync()
    {
        var owner = await db.NewDatabaseAsync();
        await GatewayMigrator.MigrateAsync(owner, DateTimeOffset.UtcNow, default);
        var app = new NpgsqlConnectionStringBuilder(owner) { Username = "gateway_app_login", Password = PostgresFixture.AppPassword }.ConnectionString;
        return (owner, app);
    }
}

/// <summary>Rolling upgrade (design 05, section 6): a minor release only adds to the schema, and a reader refuses a format it cannot read.</summary>
[Trait("Category", "Integration")]
public sealed class RollingUpgradeTests(PostgresFixture db)
{
    [Fact]
    public void No_script_after_the_baseline_of_a_major_removes_renames_or_retypes_anything()
    {
        foreach (var script in GatewayMigrator.Scripts().Skip(1))
        {
            GatewayMigrator.FindDestructive(script).Should().BeEmpty($"{script.Name} runs while the release before still reads the schema; a removal waits for the next major version");
        }
    }

    [Theory]
    [InlineData("ALTER TABLE prism_gateway.quotas DROP COLUMN limit_value;")]
    [InlineData("ALTER TABLE prism_gateway.quotas RENAME COLUMN limit_value TO amount;")]
    [InlineData("ALTER TABLE prism_gateway.quotas ALTER COLUMN limit_value TYPE bigint;")]
    [InlineData("DROP TABLE prism_gateway.usage_daily;")]
    [InlineData("TRUNCATE prism_gateway.usage_daily;")]
    public void The_check_finds_a_destructive_statement(string sql) =>
        GatewayMigrator.FindDestructive(new MigrationScript(2, "V0002__x.sql", sql, "")).Should().ContainSingle();

    [Fact]
    public void The_check_lets_an_additive_script_and_its_comments_through() =>
        GatewayMigrator.FindDestructive(new MigrationScript(2, "V0002__x.sql", """
            -- Do not DROP COLUMN here; the release before still reads it.
            ALTER TABLE prism_gateway.quotas ADD COLUMN note text;
            CREATE INDEX quotas_note ON prism_gateway.quotas (note);
            """, "")).Should().BeEmpty();

    [Fact]
    public async Task A_record_in_a_newer_format_is_refused_and_not_misread()
    {
        var tenant = StoreFixtures.Tenant("format");
        var ledger = db.AppStores().Ledger;
        await ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now)], default);
        await PostgresFixture.ExecuteAsync(db.OwnerConnectionString, $"UPDATE prism_gateway.usage_records SET format_version = 2 WHERE tenant_id = '{tenant}'");

        await ledger.Invoking(l => l.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default).AsTask())
            .Should().ThrowAsync<GatewayUnavailableException>().WithMessage("*format 2*Upgrade the host*");
    }

    [Fact]
    public async Task Expired_monthly_partitions_are_dropped_whole_and_a_second_run_drops_nothing()
    {
        var owner = await db.NewDatabaseAsync();
        await GatewayMigrator.MigrateAsync(owner, DateTimeOffset.UtcNow, default);
        await PostgresFixture.ExecuteAsync(owner, "SELECT prism_gateway.ensure_partitions('2001-01-01', 3)");

        var dropped = await GatewayMigrator.DropExpiredPartitionsAsync(owner, new DateOnly(2001, 3, 10), default);

        dropped.Should().Equal("usage_records_y2001m01", "usage_records_y2001m02");
        (await PostgresFixture.ScalarAsync(owner, "SELECT count(*) FROM pg_class WHERE relname IN ('usage_records_y2001m03', 'usage_records_default')")).Should().Be(2L);
        (await GatewayMigrator.DropExpiredPartitionsAsync(owner, new DateOnly(2001, 3, 10), default)).Should().BeEmpty();
    }
}
