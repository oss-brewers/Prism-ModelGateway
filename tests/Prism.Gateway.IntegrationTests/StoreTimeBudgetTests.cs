using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Conformance;
using Prism.Gateway.Storage;
using Prism.Gateway.Stores.PostgreSql;
using Prism.Gateway.Usage;

namespace Prism.Gateway.IntegrationTests;

/// <summary>The time budget of the PostgreSQL stores (design 05, section 9): the round trips of each operation, counted on the wire by a proxy,
/// and its time at the 95th percentile. The round trips hold anywhere, so they run in the integration tier; the times are the Perf tier's and
/// hold on the reference deployment of design 10, section 8, where PostgreSQL runs on a machine of its own: elsewhere the test reports what it
/// measured and skips, and with <c>PRISM_GATEWAY_REFERENCE_DEPLOYMENT=1</c> it enforces the budget.</summary>
public sealed class StoreTimeBudgetTests(PostgresFixture db) : IAsyncLifetime
{
    private const int Warmup = 20;
    private const int Counted = 10;
    private const int Timed = 200;
    private const string ReferenceDeployment = "PRISM_GATEWAY_REFERENCE_DEPLOYMENT";

    private RoundTripProxy _proxy = null!;
    private Stores _stores = null!;

    public static TheoryData<string, int> RoundTripBudgets => new()
    {
        { "flush", 1 },
        { "quota read", 1 },
        { "settings read", 1 },
        { "warning mark", 1 },
        { "settings write", 1 },
        { "page of 100", 1 },
        { "sum over 31 days", 1 },
    };

    public static TheoryData<string, double> TimeBudgets => new()
    {
        { "flush", 15 },
        { "quota read", 3 },
        { "settings read", 3 },
        { "warning mark", 3 },
        { "settings write", 5 },
        { "page of 100", 10 },
        { "sum over 31 days", 20 },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(RoundTripBudgets))]
    public async Task Each_operation_takes_the_round_trips_of_its_budget(string operation, int roundTrips)
    {
        var work = _stores.Operation(operation);
        for (var i = 0; i < Warmup; i++)
        {
            await work(i);
        }

        var counted = await _proxy.CountAsync(async () =>
        {
            for (var i = 0; i < Counted; i++)
            {
                await work(Warmup + i);
            }
        });

        (counted / (double)Counted).Should().Be(roundTrips, $"design 05, section 9 gives {operation} {roundTrips} round trip(s)");
    }

    [Theory]
    [Trait("Category", "Perf")]
    [MemberData(nameof(TimeBudgets))]
    public async Task Each_operation_takes_at_most_its_time_at_the_95th_percentile(string operation, double milliseconds)
    {
        var work = _stores.Operation(operation);
        for (var i = 0; i < Warmup; i++)
        {
            await work(i);
        }

        var times = new double[Timed];
        for (var i = 0; i < Timed; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await work(Warmup + i);
            times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        Array.Sort(times);
        var p95 = times[(int)Math.Ceiling(Timed * 0.95) - 1];
        var measured = $"{operation}: p50 {times[Timed / 2]:F2} ms, p95 {p95:F2} ms, budget {milliseconds} ms";
        TestContext.Current.TestOutputHelper?.WriteLine(measured);
        if (Environment.GetEnvironmentVariable(ReferenceDeployment) != "1")
        {
            // A budget holds where PostgreSQL runs on a machine of its own; a container on a developer's machine is not that.
            Assert.Skip($"{measured}. The budget is enforced on the reference deployment ({ReferenceDeployment}=1).");
        }

        p95.Should().BeLessThanOrEqualTo(milliseconds, $"design 05, section 9 gives {operation} {milliseconds} ms at the 95th percentile");
    }

    public async ValueTask InitializeAsync()
    {
        var owner = await db.NewDatabaseAsync();
        await GatewayMigrator.MigrateAsync(owner, DateTimeOffset.UtcNow, default);
        var direct = new NpgsqlConnectionStringBuilder(owner) { Username = "gateway_app_login", Password = PostgresFixture.AppPassword };
        _proxy = new RoundTripProxy(direct.Host!, direct.Port);
        var proxied = new NpgsqlConnectionStringBuilder(direct.ConnectionString) { Host = "127.0.0.1", Port = _proxy.Port, SslMode = SslMode.Disable };
        _stores = await Stores.CreateAsync(direct.ConnectionString, proxied.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await _stores.DisposeAsync();
        await _proxy.DisposeAsync();
    }

    private sealed class Stores : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _data;
        private readonly PostgreSqlUsageLedger _ledger;
        private readonly PostgreSqlQuotaStore _quotas;
        private readonly PostgreSqlTenantSettingsStore _settings;
        private readonly string _tenant = StoreFixtures.Tenant("budget");
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        private int _settingsVersion;

        private Stores(NpgsqlDataSource data)
        {
            _data = data;
            var source = new GatewayDataSource(data, Options.Create(new PostgreSqlStoreOptions { AllowInsecureTransport = true, SumsFromRollup = true }));
            _ledger = new PostgreSqlUsageLedger(source, TimeProvider.System);
            _quotas = new PostgreSqlQuotaStore(source, TimeProvider.System);
            _settings = new PostgreSqlTenantSettingsStore(source, TimeProvider.System);
        }

        public static async Task<Stores> CreateAsync(string direct, string proxied)
        {
            // 40 days of records, rolled up, so that a sum over 31 days is read from the roll-up; written directly, not through the proxy.
            var seedSource = new GatewayDataSource(NpgsqlDataSource.Create(direct), Options.Create(new PostgreSqlStoreOptions { AllowInsecureTransport = true }));
            var stores = new Stores(NpgsqlDataSource.Create(proxied));
            var seed = new PostgreSqlUsageLedger(seedSource, TimeProvider.System);
            for (var day = 40; day >= 2; day--)
            {
                await seed.AppendAsync(stores._tenant, [.. Enumerable.Range(0, 20).Select(i => StoreFixtures.Record(stores._tenant, stores._now.AddDays(-day).AddMinutes(i * 7), feature: $"f{i % 4}"))], default);
            }

            await new UsageRollupService(seedSource, new Shifted(TimeSpan.FromMinutes(2)), NullLogger<UsageRollupService>.Instance).RunOnceAsync(TimeSpan.FromDays(45), default);
            await new PostgreSqlQuotaStore(seedSource, TimeProvider.System).SetLimitsAsync(stores._tenant, new TenantQuotas { TokensPerDay = 1_000_000_000, CostPerMonth = 1_000_000m }, "seed", default);
            stores._settingsVersion = (await new PostgreSqlTenantSettingsStore(seedSource, TimeProvider.System).UpdateAsync(stores._tenant, new TenantModelSettings { RetentionDays = 400 }, 0, "seed", default)).Version;
            await seedSource.DataSource.DisposeAsync();
            return stores;
        }

        public Func<int, Task> Operation(string name) => name switch
        {
            "flush" => async i => await _ledger.AppendAsync(_tenant, [.. Enumerable.Range(0, 100).Select(r => StoreFixtures.Record(_tenant, _now.AddMilliseconds(-(i * 100) - r)))], default),
            "quota read" => async _ => await _quotas.GetUsageAsync(_tenant, _now, default),
            "settings read" => async _ => await _settings.GetAsync(_tenant, null, default),
            "warning mark" => async i => await _quotas.MarkWarnedAsync(_tenant, QuotaKind.TokensPerDay, DateOnly.FromDateTime(_now.UtcDateTime).AddDays(-i), _now, default),
            "settings write" => async _ => _settingsVersion = (await _settings.UpdateAsync(_tenant, new TenantModelSettings { RetentionDays = 400 + _settingsVersion }, _settingsVersion, "budget", default)).Version,
            "page of 100" => async _ => await _ledger.QueryAsync(_tenant, new UsageQuery(new UsageFilter { From = _now.AddDays(-41), To = _now.AddDays(-1) }), default),
            "sum over 31 days" => async _ => await _ledger.SumAsync(_tenant, new UsageSumQuery(new UsageFilter { From = Day(-33), To = Day(-2) }, [UsageDimension.Feature]), default),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };

        private DateTimeOffset Day(int offset) => new(_now.UtcDateTime.Date.AddDays(offset), TimeSpan.Zero);

        public ValueTask DisposeAsync() => _data.DisposeAsync();
    }

    private sealed class Shifted(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
