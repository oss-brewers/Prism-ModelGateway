using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Lifecycle;
using Prism.Gateway.Storage;
using Prism.Gateway.Stores.PostgreSql;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.IntegrationTests;

/// <summary>Hosts of the full gateway on PostgreSQL under the application role, and fresh databases for tests whose state would meet another's.</summary>
internal static class Proving
{
    public static Task<GatewayTestHost> HostAsync(string appConnectionString, string tenant, Action<GatewayTestHost.Builder>? configure = null)
    {
        var builder = GatewayTestHost.Create().WithTenant(tenant)
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true, Usage = new UsageDetails { InputTokenCount = 60, OutputTokenCount = 40 } })
            .WithSetting("Stores:PostgreSql:ConnectionString", appConnectionString)
            .WithSetting("Stores:PostgreSql:AllowInsecureTransport", "true")
            .WithGateway(g => g.AddPostgreSqlStores())
            .WithServices(s => s.AddSingleton<TimeProvider>(TimeProvider.System))
            .Grant();
        configure?.Invoke(builder);
        return builder.BuildAsync();
    }

    /// <summary>A new database on the fixture's server, migrated by the owner; the application login of the fixture reaches it.</summary>
    public static async Task<(string Owner, string App)> FreshAsync(PostgresFixture db)
    {
        var owner = await db.NewDatabaseAsync();
        await GatewayMigrator.MigrateAsync(owner, DateTimeOffset.UtcNow, default);
        return (owner, App(owner));
    }

    public static string App(string owner) =>
        new NpgsqlConnectionStringBuilder(owner) { Username = "gateway_app_login", Password = PostgresFixture.AppPassword, MaxPoolSize = 10 }.ConnectionString;

    public static GatewayDataSource Source(string app) =>
        new(NpgsqlDataSource.Create(app), Microsoft.Extensions.Options.Options.Create(new PostgreSqlStoreOptions { AllowInsecureTransport = true }));

    public static async Task<long> CountAsync(string owner, string table, string tenant) =>
        (long)(await PostgresFixture.ScalarAsync(owner, $"SELECT count(*) FROM prism_gateway.{table} WHERE tenant_id = '{tenant}'"))!;

    /// <summary>Runs the roll-up until the tenant has daily rows: the roll-up services of other hosts on the database may hold its lock for a moment.</summary>
    public static async Task RollUpAsync(GatewayTestHost host, string owner, string tenant)
    {
        var rollup = host.Services.GetRequiredService<UsageRollupService>();
        for (var i = 0; i < 100 && await CountAsync(owner, "usage_daily", tenant) == 0; i++)
        {
            await rollup.RunOnceAsync(TimeSpan.FromDays(1), default);
            await Task.Delay(50);
        }

        (await CountAsync(owner, "usage_daily", tenant)).Should().BeGreaterThan(0, "the roll-up ran for the tenant");
    }

    public static readonly string[] TenantTables = ["usage_records", "usage_daily", "quotas", "quota_usage", "tenant_settings"];
}

/// <summary>GW-STO-2: one PostgreSQL database is the gateway's only service, beside other products' schemas, with no extension.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOnlyDeploymentTests(PostgresFixture db)
{
    [Fact]
    public async Task The_gateway_with_its_durable_stores_runs_on_one_postgresql_database_and_no_other_service()
    {
        var (owner, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("only");
        await using var host = await Proving.HostAsync(app, tenant);
        await host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, tenant, new TenantQuotas { TokensPerDay = 1_000 }, default);
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, tenant, new TenantModelSettings { CaptureContent = false }, 0, default);
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.FlushAsync();

        host.Ledger.Should().BeOfType<PostgreSqlUsageLedger>();
        host.Services.GetRequiredService<IQuotaStore>().Should().BeOfType<PostgreSqlQuotaStore>();
        host.Services.GetRequiredService<ITenantSettingsStore>().Should().BeOfType<PostgreSqlTenantSettingsStore>();
        foreach (var table in new[] { "usage_records", "quotas", "quota_usage", "tenant_settings" })
        {
            (await Proving.CountAsync(owner, table, tenant)).Should().BeGreaterThan(0, $"{table} holds the tenant's durable state, in the one database");
        }
    }

    [Fact]
    public async Task Its_schema_sits_beside_another_products_schema_in_the_same_database_with_no_name_in_common()
    {
        var (owner, app) = await Proving.FreshAsync(db);
        await PostgresFixture.ExecuteAsync(owner, """
            CREATE SCHEMA other_product;
            CREATE TABLE other_product.usage_records (id int PRIMARY KEY, note text);
            CREATE TABLE other_product.tenant_settings (id int PRIMARY KEY);
            INSERT INTO other_product.usage_records VALUES (1, 'not the gateway''s');
            """);
        var tenant = StoreFixtures.Tenant("beside");
        await using var host = await Proving.HostAsync(app, tenant);
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.FlushAsync();

        (await Proving.CountAsync(owner, "usage_records", tenant)).Should().Be(1);
        (await PostgresFixture.ScalarAsync(owner, "SELECT count(*) FROM other_product.usage_records")).Should().Be(1L, "the other product's rows are untouched");
        var outside = await PostgresFixture.ScalarAsync(owner, """
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relname LIKE '%usage%'
            """);
        outside.Should().Be(0L, "every object of the gateway is in the schema prism_gateway");
        (await PostgresFixture.ScalarAsync(owner, "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public'"))
            .Should().Be(0L, "the gateway puts no function outside its schema");
    }

    [Fact]
    public async Task No_extension_is_installed()
    {
        var (owner, _) = await Proving.FreshAsync(db);
        (await PostgresFixture.ScalarAsync(owner, "SELECT count(*) FROM pg_extension WHERE extname <> 'plpgsql'")).Should().Be(0L);
    }
}

/// <summary>GW-QTA-2, GW-NFR-SCL-1: two instances on one database.</summary>
[Trait("Category", "Integration")]
public sealed class TwoInstanceTests(PostgresFixture db)
{
    private const long RollupLockKey = 0x7072_6973_6d72_6f6c; // UsageRollupService's advisory lock, "prismrol"

    [Fact]
    public async Task A_tenants_quota_used_up_on_one_instance_is_refused_on_the_other()
    {
        var tenant = StoreFixtures.Tenant("two");
        await using var first = await Proving.HostAsync(db.AppConnectionString, tenant);
        await using var second = await Proving.HostAsync(db.AppConnectionString, tenant);
        await first.Services.GetRequiredService<IQuotaStore>().SetLimitsAsync(tenant, new TenantQuotas { TokensPerDay = 100 }, "op", default);
        await (await first.ChatAsync("chat-1")).GetResponseAsync("x");
        await first.FlushAsync();
        await (await second.ChatAsync("chat-1")).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<QuotaExceededException>();
    }

    [Fact]
    public async Task A_settings_change_on_one_instance_reaches_the_other()
    {
        var tenant = StoreFixtures.Tenant("notify");
        await using var first = await Proving.HostAsync(db.AppConnectionString, tenant);
        await using var second = await Proving.HostAsync(db.AppConnectionString, tenant);
        await second.ChatAsync("chat-1");
        await first.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, tenant, new TenantModelSettings { PermittedConnections = [] }, 0, default);
        for (var i = 0; i < 100; i++)
        {
            try
            {
                await second.ChatAsync("chat-1");
                await Task.Delay(50);
            }
            catch (ModelNotPermittedException)
            {
                return;
            }
        }

        throw new Xunit.Sdk.XunitException("The change did not reach the second instance.");
    }

    [Fact]
    public async Task The_roll_up_runs_on_one_instance_at_a_time()
    {
        var (owner, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("rolllock");
        await new PostgreSqlUsageLedger(Proving.Source(app), TimeProvider.System).AppendAsync(tenant, [StoreFixtures.Record(tenant, DateTimeOffset.UtcNow.AddHours(-30))], default);
        var instance = new UsageRollupService(Proving.Source(app), TimeProvider.System, NullLogger<UsageRollupService>.Instance);

        await using (var other = new NpgsqlConnection(app))
        {
            await other.OpenAsync();
            await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({RollupLockKey})", other))
            {
                await take.ExecuteNonQueryAsync(); // another instance is rolling up
            }

            (await instance.RunOnceAsync(TimeSpan.FromDays(3), default)).Should().Be(0, "a second instance does not roll up while the first holds the lock");
            (await Proving.CountAsync(owner, "usage_daily", tenant)).Should().Be(0);
            await using var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({RollupLockKey})", other);
            await release.ExecuteNonQueryAsync(); // a pooled connection would keep a session lock after it is closed
        }

        (await instance.RunOnceAsync(TimeSpan.FromDays(3), default)).Should().BeGreaterThan(0, "the lock is free again");
        (await Proving.CountAsync(owner, "usage_daily", tenant)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Neither_instance_needs_the_other_for_a_correct_answer()
    {
        var tenant = StoreFixtures.Tenant("alone");
        var first = await Proving.HostAsync(db.AppConnectionString, tenant);
        await using var second = await Proving.HostAsync(db.AppConnectionString, tenant);
        await first.Services.GetRequiredService<IQuotaStore>().SetLimitsAsync(tenant, new TenantQuotas { TokensPerDay = 1_000 }, "op", default);
        await (await first.ChatAsync("chat-1")).GetResponseAsync("x");
        await first.FlushAsync();
        await first.DisposeAsync(); // the first instance is gone

        (await (await second.ChatAsync("chat-1")).GetResponseAsync("x")).Text.Should().Be("ok");
        await second.FlushAsync();
        (await second.Services.GetRequiredService<IQuotaStore>().GetUsageAsync(tenant, DateTimeOffset.UtcNow, default)).Used(QuotaKind.TokensPerDay)
            .Should().Be(200, "the counters are in the database, not in either instance");
        (await second.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default)).Records.Should().HaveCount(2);
    }
}

/// <summary>GW-USE-9: retention of records and of the daily roll-up, each on a fresh database, since a run purges every tenant it finds.</summary>
[Trait("Category", "Integration")]
public sealed class UsageRetentionTests(PostgresFixture db)
{
    [Fact]
    public async Task Records_past_retention_are_removed_and_those_within_it_are_kept()
    {
        var (_, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("ret");
        await using var host = await Proving.HostAsync(app, tenant);
        var now = DateTimeOffset.UtcNow;
        var old = StoreFixtures.Record(tenant, now.AddMonths(-14));
        var kept = StoreFixtures.Record(tenant, now.AddMonths(-12));
        await host.Ledger.AppendAsync(tenant, [old, kept], default);

        var run = await host.Services.GetRequiredService<UsageRetention>().RunOnceAsync(default);

        run.Removed.Records.Should().Be(1);
        (await host.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default)).Records.Select(r => r.Id).Should().Equal(kept.Id);
    }

    [Fact]
    public async Task A_tenants_shorter_period_applies()
    {
        var (_, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("short");
        await using var host = await Proving.HostAsync(app, tenant);
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, tenant, new TenantModelSettings { RetentionDays = 40 }, 0, default);
        var now = DateTimeOffset.UtcNow;
        var kept = StoreFixtures.Record(tenant, now.AddDays(-10));
        await host.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, now.AddDays(-60)), kept], default);

        await host.Services.GetRequiredService<UsageRetention>().RunOnceAsync(default);

        (await host.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default)).Records.Select(r => r.Id).Should().Equal(kept.Id);
    }

    [Fact]
    public async Task A_tenant_cannot_lengthen_the_deployments_period()
    {
        var (_, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("long");
        await using var host = await Proving.HostAsync(app, tenant);
        // Stored settings wider than the deployment allows, as an older release or a direct write might leave them.
        await host.Services.GetRequiredService<ITenantSettingsStore>().UpdateAsync(tenant, new TenantModelSettings { RetentionDays = 10_000 }, 0, "op", default);
        var now = DateTimeOffset.UtcNow;
        var kept = StoreFixtures.Record(tenant, now.AddMonths(-1));
        await host.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, now.AddMonths(-14)), kept], default);

        await host.Services.GetRequiredService<UsageRetention>().RunOnceAsync(default);

        (await host.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default)).Records.Select(r => r.Id).Should().Equal(kept.Id);
    }

    [Fact]
    public async Task A_whole_month_is_dropped_as_a_partition()
    {
        var (owner, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("month");
        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-15);
        await PostgresFixture.ExecuteAsync(owner, $"SELECT prism_gateway.ensure_partitions('{month:yyyy-MM-dd}', 1)");
        var ledger = new PostgreSqlUsageLedger(Proving.Source(app), TimeProvider.System);
        await ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(3))], default);

        var dropped = await GatewayMigrator.DropExpiredPartitionsAsync(owner, DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-13)), default);

        dropped.Should().Equal($"usage_records_y{month:yyyy}m{month:MM}");
        (await Proving.CountAsync(owner, "usage_records", tenant)).Should().Be(0);
        (await PostgresFixture.ScalarAsync(owner, "SELECT count(*) FROM pg_class WHERE relname = 'usage_records_default'")).Should().Be(1L);
    }

    [Fact]
    public async Task The_purge_can_be_interrupted_and_resumed()
    {
        var (_, app) = await Proving.FreshAsync(db);
        var a = StoreFixtures.Tenant("resume-a");
        var b = StoreFixtures.Tenant("resume-b");
        await using var host = await Proving.HostAsync(app, a);
        var old = DateTimeOffset.UtcNow.AddMonths(-14);
        await host.Ledger.AppendAsync(a, [StoreFixtures.Record(a, old)], default);
        await host.Ledger.AppendAsync(b, [StoreFixtures.Record(b, old)], default);
        var retention = host.Services.GetRequiredService<UsageRetention>();

        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            await retention.Invoking(r => r.RunOnceAsync(cancelled.Token).AsTask()).Should().ThrowAsync<OperationCanceledException>();
        }

        (await retention.PurgeTenantAsync(a, default)).Records.Should().Be(1); // interrupted after the first tenant
        var resumed = await retention.RunOnceAsync(default);
        resumed.Removed.Records.Should().Be(1, "the run that resumes removes what is left, and the first tenant's purge is not repeated");
        (await retention.RunOnceAsync(default)).Removed.Records.Should().Be(0, "a purge is safe to run twice");
    }

    [Fact]
    public async Task Daily_rows_follow_their_own_period()
    {
        var (owner, app) = await Proving.FreshAsync(db);
        var tenant = StoreFixtures.Tenant("daily");
        await using var host = await Proving.HostAsync(app, tenant);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var kept = today.AddMonths(-20);  // past the records' 13 months, within the roll-up's 36
        var removed = today.AddMonths(-40);
        foreach (var day in new[] { kept, removed })
        {
            await PostgresFixture.ExecuteAsync(owner, $"""
                INSERT INTO prism_gateway.usage_daily (tenant_id, day, kind, connection, provider, model, feature, outcome, currency, calls, attempts,
                    input_tokens, output_tokens, cached_input_tokens, cache_write_tokens, reasoning_tokens, units, duration_ms, cost, updated_at)
                VALUES ('{tenant}', '{day:yyyy-MM-dd}', 'chat', 'c', 'p', 'm', 'f', 'succeeded', '', 1, 1, 1, 1, 0, 0, 0, 0, 1, NULL, now())
                """);
        }

        await host.Services.GetRequiredService<UsageRetention>().PurgeTenantAsync(tenant, default);

        (await PostgresFixture.ScalarAsync(owner, $"SELECT string_agg(to_char(day, 'YYYY-MM-DD'), ',') FROM prism_gateway.usage_daily WHERE tenant_id = '{tenant}'"))
            .Should().Be($"{kept:yyyy-MM-dd}");
    }
}

/// <summary>GW-TEN-6: deleting a tenant.</summary>
[Trait("Category", "Integration")]
public sealed class TenantDeletionTests(PostgresFixture db)
{
    private async Task<GatewayTestHost> SeededAsync(string tenant)
    {
        var host = await Proving.HostAsync(db.AppConnectionString, tenant);
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, tenant, new TenantModelSettings { CaptureContent = true }, 0, default);
        await host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, tenant, new TenantQuotas { TokensPerDay = 1_000_000 }, default);
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.FlushAsync();
        await Proving.RollUpAsync(host, db.OwnerConnectionString, tenant);
        return host;
    }

    [Fact]
    public async Task After_deletion_no_table_holds_a_row_of_the_tenant_and_the_report_matches_what_was_removed()
    {
        var tenant = StoreFixtures.Tenant("del");
        await using var host = await SeededAsync(tenant);
        var before = new Dictionary<string, long>();
        foreach (var table in Proving.TenantTables)
        {
            before[table] = await Proving.CountAsync(db.OwnerConnectionString, table, tenant);
        }

        var report = await host.Administration.DeleteTenantAsync(GatewayTestHost.Operator, tenant, default);

        foreach (var table in Proving.TenantTables)
        {
            (await Proving.CountAsync(db.OwnerConnectionString, table, tenant)).Should().Be(0, table);
        }

        report.SettingsVersions.Should().Be((int)before["tenant_settings"]);
        report.Usage.Records.Should().Be(before["usage_records"]);
        report.Usage.DailyRows.Should().Be(before["usage_daily"]);
        report.Usage.Counters.Should().Be(before["quota_usage"]);
    }

    [Fact]
    public async Task Another_tenants_data_is_untouched()
    {
        var tenant = StoreFixtures.Tenant("del-a");
        var other = StoreFixtures.Tenant("del-b");
        await using var host = await SeededAsync(tenant);
        await using (var otherHost = await SeededAsync(other))
        {
        }

        var before = new Dictionary<string, long>();
        foreach (var table in Proving.TenantTables)
        {
            before[table] = await Proving.CountAsync(db.OwnerConnectionString, table, other);
        }

        await host.Administration.DeleteTenantAsync(GatewayTestHost.Operator, tenant, default);

        foreach (var table in Proving.TenantTables)
        {
            (await Proving.CountAsync(db.OwnerConnectionString, table, other)).Should().Be(before[table], table);
        }

        before.Values.Should().OnlyContain(c => c > 0, "the other tenant had a row in every table");
    }

    [Fact]
    public async Task The_tenants_cached_clients_are_gone_and_a_call_after_deletion_starts_with_nothing()
    {
        var tenant = StoreFixtures.Tenant("del-fresh");
        await using var host = await Proving.HostAsync(db.AppConnectionString, tenant);
        // A rate limit lives in the tenant's cached client: one request a minute.
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, tenant,
            new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["scripted"] = new(1, null) } }, 0, default);
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await (await host.ChatAsync("chat-1")).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelThrottledException>();

        await host.Administration.DeleteTenantAsync(GatewayTestHost.Operator, tenant, default);

        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x"); // no limit and no limiter left from before
        await host.FlushAsync();
        (await host.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default)).Records.Should().HaveCount(2, "only the calls made after the deletion");
        (await host.Administration.GetSettingsAsync(GatewayTestHost.Operator, tenant, default)).Should().BeNull();
    }
}

/// <summary>GW-TEN-6: exporting a tenant, in the documented format (a zip of newline-delimited JSON files and a manifest).</summary>
[Trait("Category", "Integration")]
public sealed class TenantExportTests(PostgresFixture db)
{
    private const string SecretValue = "sk-export-never-0123456789";

    private async Task<(Dictionary<string, string> Files, JsonElement Manifest, byte[] Archive)> ExportAsync(string tenant, string other)
    {
        await using var host = await Proving.HostAsync(db.AppConnectionString, tenant, b => b
            .WithSetting($"Secrets:Tenants:{tenant}:own-key", SecretValue)
            .WithSetting($"Secrets:Tenants:{other}:own-key", SecretValue));
        foreach (var t in new[] { tenant, other })
        {
            await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, t, new TenantModelSettings
            {
                Connections = new Dictionary<string, TenantConnection> { ["scripted"] = new() { Credential = new SecretReference("own-key") } },
            }, 0, default);
            await host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, t, new TenantQuotas { TokensPerDay = 1_000_000 }, default);
            await (await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Tenant = t }, default)).GetResponseAsync("x");
        }

        await host.FlushAsync();
        await Proving.RollUpAsync(host, db.OwnerConnectionString, tenant);
        using var destination = new MemoryStream();
        await host.Administration.ExportTenantAsync(GatewayTestHost.Operator, tenant, destination, default);
        var bytes = destination.ToArray();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                files[entry.FullName] = await reader.ReadToEndAsync();
            }
        }

        return (files, JsonDocument.Parse(files["manifest.json"]).RootElement.Clone(), bytes);
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task The_export_holds_every_tables_rows_for_the_tenant_and_nothing_of_another()
    {
        var tenant = StoreFixtures.Tenant("exp");
        var other = StoreFixtures.Tenant("exp-other");
        var (files, _, _) = await ExportAsync(tenant, other);

        foreach (var table in Proving.TenantTables)
        {
            var lines = Lines(files[$"{table}.ndjson"]);
            lines.Should().HaveCount((int)await Proving.CountAsync(db.OwnerConnectionString, table, tenant), table);
            lines.Should().NotBeEmpty(table);
            lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("tenant_id").GetString()).Should().OnlyContain(t => t == tenant, table);
        }

        string.Concat(files.Values).Should().NotContain(other);
    }

    [Fact]
    public async Task The_export_holds_no_credential_only_references()
    {
        var tenant = StoreFixtures.Tenant("exp-cred");
        var (files, _, archive) = await ExportAsync(tenant, StoreFixtures.Tenant("exp-cred-o"));

        files["tenant_settings.ndjson"].Should().Contain("own-key", "the reference is exported");
        string.Concat(files.Values).Should().NotContain(SecretValue);
        Encoding.UTF8.GetString(archive).Should().NotContain(SecretValue);
    }

    [Fact]
    public async Task The_export_can_be_read_back_by_the_documented_format()
    {
        var tenant = StoreFixtures.Tenant("exp-fmt");
        var (files, manifest, _) = await ExportAsync(tenant, StoreFixtures.Tenant("exp-fmt-o"));

        manifest.GetProperty("format").GetString().Should().Be(TenantExportFormat.FormatName);
        manifest.GetProperty("format_version").GetInt32().Should().Be(TenantExportFormat.FormatVersion);
        manifest.GetProperty("tenant").GetString().Should().Be(tenant);
        var listed = manifest.GetProperty("files").EnumerateArray().ToList();
        listed.Select(f => f.GetProperty("name").GetString()).Should().BeEquivalentTo(files.Keys.Where(k => k != "manifest.json"));
        foreach (var file in listed)
        {
            var content = files[file.GetProperty("name").GetString()!];
            Lines(content).Length.Should().Be(file.GetProperty("rows").GetInt32());
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))).Should().BeEquivalentTo(file.GetProperty("sha256").GetString());
        }

        var record = JsonDocument.Parse(Lines(files["usage_records.ndjson"])[0]).RootElement;
        record.GetProperty("format_version").GetInt32().Should().Be(UsageRecord.CurrentFormatVersion);
        record.GetProperty("input_tokens").GetInt64().Should().Be(60);
    }
}
