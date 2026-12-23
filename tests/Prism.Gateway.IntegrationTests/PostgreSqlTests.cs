using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Prism.Gateway.Conformance;
using Prism.Gateway.Storage;
using Prism.Gateway.Stores.PostgreSql;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.IntegrationTests;

/// <summary>TCK-GATEWAY-STORE on PostgreSQL, under the application role.</summary>
[Trait("Category", "Conformance")]
public sealed class PostgreSqlStoreConformance(PostgresFixture db) : StoreConformance
{
    protected override ValueTask<StoreSet> CreateStoresAsync() => ValueTask.FromResult(db.AppStores());
}

/// <summary>TCK-GATEWAY-TENANCY on PostgreSQL, through the interfaces.</summary>
[Trait("Category", "Conformance")]
public sealed class PostgreSqlTenancyConformance(PostgresFixture db) : TenancyConformance
{
    protected override ValueTask<StoreSet> CreateStoresAsync() => ValueTask.FromResult(db.AppStores());

    [Fact]
    public async Task Raw_sql_under_the_application_role_sees_only_the_tenant_of_its_session_and_writes_nothing_of_another()
    {
        var stores = db.AppStores();
        var (a, b, _) = await SeedAsync(stores);
        await using var connection = new NpgsqlConnection(db.AppConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand($"SELECT set_config('prism.tenant_id', '{a}', true)", connection, transaction))
        {
            await set.ExecuteNonQueryAsync();
        }

        foreach (var table in new[] { "usage_records", "quotas", "quota_usage", "tenant_settings" })
        {
            await using var select = new NpgsqlCommand($"SELECT DISTINCT tenant_id FROM prism_gateway.{table}", connection, transaction);
            await using var reader = await select.ExecuteReaderAsync();
            var tenants = new List<string>();
            while (await reader.ReadAsync())
            {
                tenants.Add(reader.GetString(0));
            }

            tenants.Should().NotContain(b, table).And.Contain(a, table);
        }

        await using (var delete = new NpgsqlCommand($"DELETE FROM prism_gateway.quotas WHERE tenant_id = '{b}'", connection, transaction))
        {
            (await delete.ExecuteNonQueryAsync()).Should().Be(0);
        }

        await using var insert = new NpgsqlCommand($"INSERT INTO prism_gateway.quotas (tenant_id, kind, limit_value, updated_at, updated_by) VALUES ('{b}', 'cost_day', 1, now(), 'x')", connection, transaction);
        await insert.Invoking(i => i.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "42501");
    }

    [Fact]
    public async Task With_no_session_setting_nothing_is_returned_and_nothing_is_written()
    {
        await SeedAsync(db.AppStores());
        (await PostgresFixture.ScalarAsync(db.AppConnectionString, "SELECT count(*) FROM prism_gateway.usage_records")).Should().Be(0L);
        await FluentActions.Invoking(() => PostgresFixture.ExecuteAsync(db.AppConnectionString,
                "INSERT INTO prism_gateway.quotas (tenant_id, kind, limit_value, updated_at, updated_by) VALUES ('x', 'cost_day', 1, now(), 'x')"))
            .Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task A_partition_cannot_be_named_by_the_application_role()
    {
        var partition = (string)(await PostgresFixture.ScalarAsync(db.OwnerConnectionString,
            "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'prism_gateway' AND c.relname LIKE 'usage_records_y%' LIMIT 1"))!;
        await FluentActions.Invoking(() => PostgresFixture.ScalarAsync(db.AppConnectionString, $"SELECT count(*) FROM prism_gateway.{partition}"))
            .Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "42501");
    }
}

[Trait("Category", "Integration")]
public sealed class MigrationTests(PostgresFixture db)
{
    [Fact]
    public async Task An_empty_database_reaches_the_current_version_and_running_twice_changes_nothing()
    {
        var database = await db.NewDatabaseAsync();
        var first = await GatewayMigrator.MigrateAsync(database, DateTimeOffset.UtcNow, default);
        first.Applied.Should().Equal("V0001__baseline.sql");
        first.PartitionsCreated.Should().Be(24);
        var second = await GatewayMigrator.MigrateAsync(database, DateTimeOffset.UtcNow, default);
        (second.Applied.Count, second.PartitionsCreated).Should().Be((0, 0));
        (await PostgresFixture.ScalarAsync(database, "SELECT version FROM prism_gateway.schema_info")).Should().Be(GatewayMigrator.SchemaVersion);
        (await PostgresFixture.ScalarAsync(database, "SELECT count(*) FROM pg_inherits WHERE inhparent = 'prism_gateway.usage_records'::regclass")).Should().Be(25L, "24 months and a default");
        (await GatewayMigrator.PendingAsync(database, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_migrators_at_once_apply_each_script_once()
    {
        var database = await db.NewDatabaseAsync();
        var results = await Task.WhenAll(GatewayMigrator.MigrateAsync(database, DateTimeOffset.UtcNow, default), GatewayMigrator.MigrateAsync(database, DateTimeOffset.UtcNow, default));
        results.Sum(r => r.Applied.Count).Should().Be(1);
        (await PostgresFixture.ScalarAsync(database, "SELECT count(*) FROM prism_gateway.schema_history")).Should().Be(1L);
    }

    [Fact]
    public async Task A_changed_script_is_detected()
    {
        var database = await db.NewDatabaseAsync();
        await GatewayMigrator.MigrateAsync(database, DateTimeOffset.UtcNow, default);
        await PostgresFixture.ExecuteAsync(database, "UPDATE prism_gateway.schema_history SET checksum = 'tampered0000000000'");
        await FluentActions.Invoking(() => GatewayMigrator.MigrateAsync(database, DateTimeOffset.UtcNow, default))
            .Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*was changed after it was applied*");
    }

    [Fact]
    public async Task No_extension_is_installed_and_the_schema_sits_beside_another_products_schema()
    {
        (await PostgresFixture.ScalarAsync(db.OwnerConnectionString, "SELECT count(*) FROM pg_extension WHERE extname <> 'plpgsql'")).Should().Be(0L);
        await PostgresFixture.ExecuteAsync(db.OwnerConnectionString, "CREATE SCHEMA IF NOT EXISTS prism_agents; CREATE TABLE IF NOT EXISTS prism_agents.runs (id int)");
        (await PostgresFixture.ScalarAsync(db.OwnerConnectionString,
            "SELECT count(*) FROM pg_tables a JOIN pg_tables b ON a.tablename = b.tablename WHERE a.schemaname = 'prism_gateway' AND b.schemaname = 'prism_agents'")).Should().Be(0L);
    }
}

[Trait("Category", "Integration")]
public sealed class SchemaGuardTests(PostgresFixture db)
{
    [Fact]
    public async Task A_matching_schema_starts_and_a_role_that_can_bypass_row_level_security_is_refused()
    {
        await SchemaGuard.CheckAsync(db.AppSource(), refuseBypassRls: true, default);
        var owner = new GatewayDataSource(NpgsqlDataSource.Create(db.OwnerConnectionString), Microsoft.Extensions.Options.Options.Create(new PostgreSqlStoreOptions()));
        await FluentActions.Invoking(() => SchemaGuard.CheckAsync(owner, refuseBypassRls: true, default))
            .Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*bypass row-level security*");
    }

    [Fact]
    public async Task A_database_with_no_schema_or_an_old_or_a_newer_major_schema_refuses_start_up_and_names_the_command()
    {
        var empty = await db.NewDatabaseAsync();
        var source = new GatewayDataSource(NpgsqlDataSource.Create(empty), Microsoft.Extensions.Options.Options.Create(new PostgreSqlStoreOptions()));
        await FluentActions.Invoking(() => SchemaGuard.CheckAsync(source, refuseBypassRls: false, default)).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*prism-gateway migrate*");
        await GatewayMigrator.MigrateAsync(empty, DateTimeOffset.UtcNow, default);
        await PostgresFixture.ExecuteAsync(empty, "UPDATE prism_gateway.schema_info SET version = '0.9'");
        await FluentActions.Invoking(() => SchemaGuard.CheckAsync(source, refuseBypassRls: false, default)).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*older*");
        await PostgresFixture.ExecuteAsync(empty, "UPDATE prism_gateway.schema_info SET version = '2.0'");
        await FluentActions.Invoking(() => SchemaGuard.CheckAsync(source, refuseBypassRls: false, default)).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*another major*");
        await PostgresFixture.ExecuteAsync(empty, "UPDATE prism_gateway.schema_info SET version = '1.7'");
        await SchemaGuard.CheckAsync(source, refuseBypassRls: false, default); // a newer minor of the same major is accepted
    }
}

[Trait("Category", "Integration")]
public sealed class DatabaseRoleTests(PostgresFixture db)
{
    [Theory]
    [InlineData("CREATE TABLE prism_gateway.intruder (id int)")]
    [InlineData("ALTER TABLE prism_gateway.usage_records DISABLE ROW LEVEL SECURITY")]
    [InlineData("DROP TABLE prism_gateway.quotas")]
    [InlineData("UPDATE prism_gateway.schema_info SET version = '9.9'")]
    [InlineData("UPDATE prism_gateway.usage_records SET input_tokens = 0")]
    public async Task The_application_role_cannot_change_the_schema_or_rewrite_a_record(string sql) =>
        await FluentActions.Invoking(() => PostgresFixture.ExecuteAsync(db.AppConnectionString, sql)).Should().ThrowAsync<PostgresException>();

    [Fact]
    public async Task The_application_role_has_no_bypassrls() =>
        (await PostgresFixture.ScalarAsync(db.OwnerConnectionString, "SELECT rolbypassrls FROM pg_roles WHERE rolname = 'prism_gateway_app'")).Should().Be(false);
}

[Trait("Category", "Integration")]
public sealed class RowLevelSecurityTests(PostgresFixture db)
{
    [Fact]
    public async Task Every_table_but_the_schema_tables_has_row_level_security_forced_and_four_policies()
    {
        await using var connection = new NpgsqlConnection(db.OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname, c.relrowsecurity, c.relforcerowsecurity, (SELECT count(*) FROM pg_policies p WHERE p.schemaname = 'prism_gateway' AND p.tablename = c.relname)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'prism_gateway' AND c.relkind IN ('r', 'p') AND NOT c.relispartition AND c.relname NOT IN ('schema_info', 'schema_history')
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new List<string>();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
            (reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt64(3)).Should().Be((true, true, 4L), reader.GetString(0));
        }

        tables.Should().BeEquivalentTo(["usage_records", "usage_daily", "quotas", "quota_usage", "tenant_settings"]);
    }

    [Fact]
    public async Task The_setting_does_not_outlive_its_transaction_on_a_pooled_connection()
    {
        var source = db.AppSource();
        await using (var session = await TenantSession.ForTenantAsync(source, "tenant-pooled", default))
        {
            await session.CommitAsync(default);
        }

        await using var connection = await source.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT coalesce(current_setting('prism.tenant_id', true), '')", connection);
        (await command.ExecuteScalarAsync()).Should().Be(string.Empty);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlGatewayTests(PostgresFixture db)
{
    private Task<GatewayTestHost> Host(string tenant) => GatewayTestHost.Create().WithTenant(tenant)
        .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true, Usage = new UsageDetails { InputTokenCount = 60, OutputTokenCount = 40 } })
        .WithSetting("Stores:PostgreSql:ConnectionString", db.AppConnectionString)
        .WithSetting("Stores:PostgreSql:AllowInsecureTransport", "true")
        .WithGateway(g => g.AddPostgreSqlStores())
        .WithServices(s => s.AddSingleton<TimeProvider>(TimeProvider.System))
        .Grant().BuildAsync();

    [Fact]
    public async Task A_call_through_the_gateway_is_in_the_postgresql_ledger_and_its_counters()
    {
        var tenant = StoreFixtures.Tenant("e2e");
        await using var host = await Host(tenant);
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.FlushAsync();
        host.Ledger.Should().BeOfType<PostgreSqlUsageLedger>();
        (await host.Ledger.QueryAsync(tenant, new UsageQuery(StoreFixtures.All), default)).Records.Should().ContainSingle().Which.InputTokens.Should().Be(60);
        (await host.Services.GetRequiredService<IQuotaStore>().GetUsageAsync(tenant, DateTimeOffset.UtcNow, default)).Used(QuotaKind.TokensPerDay).Should().Be(100);
    }

    [Fact]
    public async Task Two_instances_on_one_database_share_a_tenants_quota()
    {
        var tenant = StoreFixtures.Tenant("two");
        await using var first = await Host(tenant);
        await using var second = await Host(tenant);
        await first.Services.GetRequiredService<IQuotaStore>().SetLimitsAsync(tenant, new TenantQuotas { TokensPerDay = 100 }, "op", default);
        await (await first.ChatAsync("chat-1")).GetResponseAsync("x");
        await first.FlushAsync();
        await (await second.ChatAsync("chat-1")).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<QuotaExceededException>();
    }

    [Fact]
    public async Task After_a_tenant_is_deleted_no_table_holds_a_row_of_it()
    {
        var tenant = StoreFixtures.Tenant("del");
        await using var host = await Host(tenant);
        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, tenant, new TenantModelSettings { CaptureContent = true }, 0, default);
        await host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, tenant, new TenantQuotas { TokensPerDay = 1_000_000 }, default);
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.Services.GetRequiredService<UsageRollupService>().RunOnceAsync(TimeSpan.FromDays(1), default);
        await host.Administration.DeleteTenantAsync(GatewayTestHost.Operator, tenant, default);
        foreach (var table in new[] { "usage_records", "usage_daily", "quotas", "quota_usage", "tenant_settings" })
        {
            (await PostgresFixture.ScalarAsync(db.OwnerConnectionString, $"SELECT count(*) FROM prism_gateway.{table} WHERE tenant_id = '{tenant}'")).Should().Be(0L, table);
        }
    }

    [Fact]
    public async Task A_settings_change_on_one_instance_reaches_the_other()
    {
        var tenant = StoreFixtures.Tenant("notify");
        await using var first = await Host(tenant);
        await using var second = await Host(tenant);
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
}
