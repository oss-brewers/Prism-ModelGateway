using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Conformance;
using Prism.Gateway.Stores.PostgreSql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Prism.Gateway.IntegrationTests.PostgresFixture))]

namespace Prism.Gateway.IntegrationTests;

/// <summary>One PostgreSQL container for the run, migrated by the owner, with a login of the application role.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string AppPassword = "app-password-for-tests";
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Environment.GetEnvironmentVariable("PRISM_GATEWAY_POSTGRES_IMAGE") is { Length: > 0 } image ? image : "postgres:17-alpine")
        .WithCommand("-c", "max_connections=500") // many hosts, each with its pool and a LISTEN connection, run in parallel
        .Build();

    public string OwnerConnectionString { get; private set; } = string.Empty;
    public string AppConnectionString { get; private set; } = string.Empty;
    public MigrationResult FirstMigration { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        OwnerConnectionString = _container.GetConnectionString();
        FirstMigration = await GatewayMigrator.MigrateAsync(OwnerConnectionString, DateTimeOffset.UtcNow, default);
        await ExecuteAsync(OwnerConnectionString, $"""
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gateway_app_login') THEN
                CREATE ROLE gateway_app_login LOGIN PASSWORD '{AppPassword}' NOBYPASSRLS; END IF; END $$;
            GRANT prism_gateway_app TO gateway_app_login;
            """);
        AppConnectionString = new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Username = "gateway_app_login", Password = AppPassword }.ConnectionString;
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    public GatewayDataSource AppSource() => new(NpgsqlDataSource.Create(AppConnectionString), Options.Create(new PostgreSqlStoreOptions { AllowInsecureTransport = true }));

    public StoreSet AppStores()
    {
        var source = AppSource();
        return new StoreSet(new PostgreSqlUsageLedger(source, TimeProvider.System), new PostgreSqlQuotaStore(source, TimeProvider.System),
            new PostgreSqlTenantSettingsStore(source, TimeProvider.System), new PostgreSqlTenantSettingsChanges(source));
    }

    /// <summary>A fresh, empty database on the same server, for migration tests.</summary>
    public async Task<string> NewDatabaseAsync()
    {
        var name = "db_" + Guid.NewGuid().ToString("N")[..12];
        await ExecuteAsync(OwnerConnectionString, $"CREATE DATABASE {name}");
        return new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Database = name }.ConnectionString;
    }

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
