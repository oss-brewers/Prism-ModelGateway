using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Conformance;
using Prism.Gateway.Stores.PostgreSql;

namespace Prism.Gateway.IntegrationTests;

/// <summary><c>TCK-GATEWAY-TENANCY</c> through SQL on PostgreSQL (design 10, section 7.5), under the application role.</summary>
[Trait("Category", "Conformance")]
public sealed class PostgreSqlDatabaseTenancyConformance(PostgresFixture db) : PostgreSqlDatabaseTenancySuite(db);

/// <summary>The suite through SQL fails a schema with a table that lacks its guards, and a role that can bypass row-level security (WP-4.4; adds to the
/// self-tests of the conformance kit).</summary>
[Trait("Category", "Conformance")]
public sealed class DatabaseConformanceKitSelfTests(PostgresFixture db)
{
    private const string BypassLogin = "tck_bypass_login";
    private const string BypassPassword = "bypass-password-for-tests";

    public static TheoryData<string, string> UnguardedTables => new()
    {
        { "no row-level security", "CREATE TABLE prism_gateway.tck_broken (tenant_id text NOT NULL, n int NOT NULL, PRIMARY KEY (tenant_id, n))" },
        { "row-level security not forced", "CREATE TABLE prism_gateway.tck_broken (tenant_id text NOT NULL, n int NOT NULL, PRIMARY KEY (tenant_id, n)); SELECT prism_gateway.enable_tenant_policies('tck_broken'); ALTER TABLE prism_gateway.tck_broken NO FORCE ROW LEVEL SECURITY" },
        { "three policies", "CREATE TABLE prism_gateway.tck_broken (tenant_id text NOT NULL, n int NOT NULL, PRIMARY KEY (tenant_id, n)); SELECT prism_gateway.enable_tenant_policies('tck_broken'); DROP POLICY tenant_delete ON prism_gateway.tck_broken" },
        { "tenant not first in the key", "CREATE TABLE prism_gateway.tck_broken (tenant_id text NOT NULL, n int NOT NULL, PRIMARY KEY (n, tenant_id)); SELECT prism_gateway.enable_tenant_policies('tck_broken')" },
    };

    [Theory]
    [MemberData(nameof(UnguardedTables))]
    public async Task The_schema_case_fails_a_table_added_without_its_guards(string flaw, string sql)
    {
        var suite = new Suite(db);
        await PostgresFixture.ExecuteAsync(await suite.OwnerAsync(), sql);

        var failure = await Record.ExceptionAsync(suite.Every_tenant_table_has_the_tenant_first_in_its_key_forced_row_level_security_and_four_policies);

        failure.Should().NotBeNull($"a table with {flaw} fails the suite");
        failure!.Message.Should().Contain("tck_broken");
    }

    [Fact]
    public async Task The_sql_and_role_cases_fail_a_role_that_can_bypass_row_level_security()
    {
        await PostgresFixture.ExecuteAsync(db.OwnerConnectionString, $"""
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{BypassLogin}') THEN
                CREATE ROLE {BypassLogin} LOGIN PASSWORD '{BypassPassword}' BYPASSRLS; END IF; END $$;
            GRANT prism_gateway_app TO {BypassLogin};
            """);
        var suite = new Suite(db, connectAs: (BypassLogin, BypassPassword));

        (await Record.ExceptionAsync(suite.A_select_without_a_where_clause_returns_only_the_session_tenants_rows_on_every_table))
            .Should().NotBeNull("a role that bypasses row-level security reads tenant B's rows under A's setting");
        (await Record.ExceptionAsync(suite.With_no_session_setting_nothing_is_returned_and_nothing_is_written))
            .Should().NotBeNull("a role that bypasses row-level security reads rows with no setting");
        (await Record.ExceptionAsync(suite.The_application_role_cannot_bypass_row_level_security_or_change_the_schema))
            .Should().NotBeNull("the role can bypass row-level security");
    }

    [Fact]
    public async Task The_guarded_schema_and_the_application_role_pass()
    {
        var suite = new Suite(db);
        await suite.Every_tenant_table_has_the_tenant_first_in_its_key_forced_row_level_security_and_four_policies();
        await suite.A_select_without_a_where_clause_returns_only_the_session_tenants_rows_on_every_table();
    }

    private sealed class Suite(PostgresFixture db, (string User, string Password)? connectAs = null) : PostgreSqlDatabaseTenancySuite(db, connectAs);
}

/// <summary>The suite through SQL on a PostgreSQL database of its own, so that the roll-up fills <c>usage_daily</c> for both tenants of the seed.</summary>
public abstract class PostgreSqlDatabaseTenancySuite(PostgresFixture db, (string User, string Password)? connectAs = null) : DatabaseTenancyConformance
{
    private Task<(string Owner, string App)>? _database;

    protected override IReadOnlyCollection<string> ExemptTables => ["schema_info", "schema_history", "rollup_state"];

    public async Task<string> OwnerAsync() => (await DatabaseAsync()).Owner;

    protected override async ValueTask<StoreSet> CreateStoresAsync()
    {
        var source = Source((await DatabaseAsync()).App);
        return new StoreSet(new PostgreSqlUsageLedger(source, TimeProvider.System), new PostgreSqlQuotaStore(source, TimeProvider.System),
            new PostgreSqlTenantSettingsStore(source, TimeProvider.System));
    }

    protected override async ValueTask<DbConnection> OpenApplicationConnectionAsync()
    {
        var app = (await DatabaseAsync()).App;
        var connection = new NpgsqlConnection(connectAs is { } login ? new NpgsqlConnectionStringBuilder(app) { Username = login.User, Password = login.Password }.ConnectionString : app);
        await connection.OpenAsync();
        return connection;
    }

    protected override async ValueTask<TwoTenantSeed> SeedAsync(StoreSet stores)
    {
        var seed = await TwoTenantSeed.SeedAsync(stores);
        // Past the commit slack of the records just written, so that the roll-up takes them.
        await new UsageRollupService(Source((await DatabaseAsync()).App), new Shifted(TimeSpan.FromMinutes(2)), NullLogger<UsageRollupService>.Instance).RunOnceAsync(TimeSpan.FromDays(1), default);
        return seed;
    }

    private Task<(string Owner, string App)> DatabaseAsync() => _database ??= CreateAsync();

    private async Task<(string Owner, string App)> CreateAsync()
    {
        var owner = await db.NewDatabaseAsync();
        await GatewayMigrator.MigrateAsync(owner, DateTimeOffset.UtcNow, default);
        return (owner, new NpgsqlConnectionStringBuilder(owner) { Username = "gateway_app_login", Password = PostgresFixture.AppPassword }.ConnectionString);
    }

    private static GatewayDataSource Source(string app) => new(NpgsqlDataSource.Create(app), Options.Create(new PostgreSqlStoreOptions { AllowInsecureTransport = true }));

    private sealed class Shifted(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
