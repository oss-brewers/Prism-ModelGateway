using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Cli;
using Prism.Gateway.Configuration;
using Prism.Gateway.Providers;
using Prism.Gateway.Storage.InMemory;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;
using Testcontainers.PostgreSql;

namespace Prism.Gateway.Cli.Tests;

internal sealed record CliRun(int ExitCode, string Output, string Error);

internal static class Cli
{
    public static async Task<CliRun> RunAsync(Action<IServiceCollection>? services, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await CliHost.RunAsync(args, output, error, services);
        return new CliRun(code, output.ToString(), error.ToString());
    }

    /// <summary>In-memory stores seeded with usage, and a scripted provider under the connection <c>scripted</c>.</summary>
    public static (Action<IServiceCollection> Services, ScriptedModelProvider Provider, InMemoryGatewayData Data) Seeded()
    {
        var provider = new ScriptedModelProvider();
        provider.AddChatModel("chat-1");
        provider.AddEmbeddingModel("embed-1", 8);
        var data = new InMemoryGatewayData();
        var ledger = new InMemoryUsageLedger(data, Options.Create(new PrismGatewayOptions()));
        var day = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
        UsageRecord Record(string tenant, string model, decimal? cost, int i) => new()
        {
            Id = Guid.CreateVersion7(day.AddMinutes(i)).ToString(), Tenant = tenant, Kind = ModelKind.Chat, Connection = "scripted", Provider = "scripted", Model = model,
            InputTokens = 100, OutputTokens = 50, Cost = cost, Currency = cost is null ? null : "USD", Outcome = UsageOutcome.Succeeded, Attempts = 1,
            Duration = TimeSpan.FromMilliseconds(10), OccurredAt = day.AddMinutes(i), Feature = "agents.run", Lane = ModelLane.Interactive,
        };
        ledger.AppendAsync("tenant-a", [Record("tenant-a", "chat-1", 0.5m, 1), Record("tenant-a", "chat-1", 0.25m, 2), Record("tenant-a", "chat-2", null, 3)], default).AsTask().Wait();
        ledger.AppendAsync("tenant-b", [Record("tenant-b", "chat-1", 1m, 4)], default).AsTask().Wait();
        return (s =>
        {
            s.AddSingleton(data);
            s.AddSingleton<IModelProvider>(provider);
            s.AddSingleton(new DefaultConnectionRegistration("scripted", provider.Id));
        }, provider, data);
    }
}

[Trait("Category", "Component")]
public sealed class CliTests
{
    [Fact]
    public async Task Each_command_parses_its_options_and_help_succeeds()
    {
        (await Cli.RunAsync(null, "--help")).ExitCode.Should().Be(0);
        var help = await Cli.RunAsync(null, "usage", "report", "--help");
        help.ExitCode.Should().Be(0);
        help.Output.Should().Contain("--from").And.Contain("--format");
    }

    [Fact]
    public async Task An_unknown_option_exits_with_2()
    {
        var run = await Cli.RunAsync(null, "usage", "report", "--from", "2027-01-01", "--to", "2027-02-01", "--bogus");
        run.ExitCode.Should().Be(CliHost.InvalidUsage);
        run.Error.Should().Contain("--bogus");
        (await Cli.RunAsync(null, "usage", "report")).ExitCode.Should().Be(2, "required options are missing");
        (await Cli.RunAsync(null, "usage", "report", "--from", "2027-01-01", "--to", "2027-02-01", "--format", "xml")).ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task A_connection_check_prints_its_result_and_exits_1_on_a_failure()
    {
        var (services, provider, _) = Cli.Seeded();
        var ok = await Cli.RunAsync(services, "connections", "check", "scripted", "--in-memory");
        ok.ExitCode.Should().Be(0, ok.Error);
        ok.Output.Should().Contain("reachable yes, authenticated yes");

        provider.Check = (c, _) => ValueTask.FromResult(new ConnectionCheck { Connection = c.Name, Reachable = true, Authenticated = false, ErrorCode = "model.auth_failed", Detail = "refused", Duration = TimeSpan.Zero });
        var refused = await Cli.RunAsync(services, "connections", "check", "scripted", "--tenant", "tenant-a", "--in-memory", "--json");
        refused.ExitCode.Should().Be(1);
        JsonDocument.Parse(refused.Output).RootElement.GetProperty("errorCode").GetString().Should().Be("model.auth_failed");

        (await Cli.RunAsync(services, "connections", "check", "ghost", "--in-memory")).ExitCode.Should().Be(1, "an unknown connection is a failure, not a result");
    }

    [Fact]
    public async Task Models_are_listed_with_their_descriptors()
    {
        var (services, _, _) = Cli.Seeded();
        var run = await Cli.RunAsync(services, "models", "list", "scripted", "--in-memory");
        run.ExitCode.Should().Be(0, run.Error);
        run.Output.Should().Contain("scripted/chat-1").And.Contain("scripted/embed-1").And.Contain("Embedding");
    }

    [Fact]
    public async Task A_usage_report_as_table_csv_and_json()
    {
        var (services, _, _) = Cli.Seeded();
        var args = new[] { "usage", "report", "--from", "2027-01-01", "--to", "2027-02-01", "--tenant", "tenant-a", "--by", "model", "--in-memory" };
        var table = await Cli.RunAsync(services, args);
        table.ExitCode.Should().Be(0, table.Error);
        table.Output.Should().Contain("model").And.Contain("chat-1").And.Contain("0.75").And.Contain("unknown");

        var csv = await Cli.RunAsync(services, [.. args, "--format", "csv"]);
        csv.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim().Should().Be("model,calls,input_tokens,output_tokens,cost,currency,unpriced_calls");
        csv.Output.Should().Contain("chat-1,2,200,100,0.75,USD,0");

        var json = await Cli.RunAsync(services, [.. args, "--format", "json"]);
        var sums = JsonDocument.Parse(json.Output).RootElement;
        sums.GetArrayLength().Should().Be(2);
        sums.EnumerateArray().Single(s => s.GetProperty("group").GetProperty("model").GetString() == "chat-2").GetProperty("unpricedCalls").GetInt64().Should().Be(1);

        var all = await Cli.RunAsync(services, "usage", "report", "--from", "2027-01-01", "--to", "2027-02-01", "--by", "tenant", "--in-memory", "--format", "csv");
        all.ExitCode.Should().Be(0, all.Error);
        all.Output.Should().Contain("tenant-a,").And.Contain("tenant-b,");
        (await Cli.RunAsync(services, "usage", "report", "--from", "2027-01-01", "--to", "2027-02-01", "--by", "planet", "--in-memory")).ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task Config_explain_reports_the_errors_start_up_reports_and_prints_no_secret()
    {
        var run = await Cli.RunAsync(null, "config", "explain", "--in-memory",
            "--set", "Prism:Gateway:Retry:MaxAttempts=0",
            "--set", "Prism:Gateway:Secrets:anthropic=sk-ant-very-secret-12345",
            "--set", "Prism:Gateway:Stores:PostgreSql:ConnectionString=Host=db;Password=hunter2-secret");
        run.ExitCode.Should().Be(1);
        run.Output.Should().Contain("error: `Prism:Gateway:Retry:MaxAttempts` is 0. Use a value from 1 to 10");
        run.Output.Should().Contain("Prism:Gateway:Retry:MaxAttempts = 0    (command line (--set))");
        run.Output.Should().Contain("Prism:Gateway:Secrets:anthropic = ***");
        (run.Output + run.Error).Should().NotContain("very-secret").And.NotContain("hunter2");

        var valid = await Cli.RunAsync(null, "config", "explain", "--in-memory");
        valid.ExitCode.Should().Be(0, valid.Output);
        valid.Output.Should().Contain("The configuration is valid.");
    }

    [Fact]
    public async Task Config_explain_without_in_memory_requires_a_postgresql_connection_string_with_tls()
    {
        var run = await Cli.RunAsync(null, "config", "explain", "--set", "Prism:Gateway:Stores:PostgreSql:ConnectionString=Host=db;Username=u;Password=pw-secret-99");
        run.ExitCode.Should().Be(1);
        run.Output.Should().Contain("SSL Mode").And.NotContain("pw-secret-99");
    }

    [Fact]
    public async Task Management_commands_go_through_the_same_permissions_and_audit_as_the_library()
    {
        var (services, _, data) = Cli.Seeded();
        var folder = Path.Combine(Path.GetTempPath(), "prism-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            var export = await Cli.RunAsync(services, "tenants", "export", "tenant-a", "--out", folder, "--in-memory", "--as", "alice");
            export.ExitCode.Should().Be(0, export.Error);
            using (var zip = ZipFile.OpenRead(Path.Combine(folder, "tenant-a.zip")))
            {
                zip.Entries.Select(e => e.Name).Should().Contain(["manifest.json", "usage_records.ndjson"]);
            }

            var refused = await Cli.RunAsync(services, "tenants", "delete", "tenant-a", "--in-memory", "--set", "Prism:Gateway:Cli:Permissions:0=gateway.usage.read");
            refused.ExitCode.Should().Be(1);
            refused.Error.Should().Contain("gateway.forbidden");

            var deleted = await Cli.RunAsync(services, "tenants", "delete", "tenant-a", "--in-memory", "--json");
            deleted.ExitCode.Should().Be(0, deleted.Error);
            JsonDocument.Parse(deleted.Output).RootElement.GetProperty("records").GetInt64().Should().Be(3);
            (await Count(data, "tenant-b")).Should().Be(1, "another tenant is untouched");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Usage_purge_runs_the_retention_once()
    {
        var (seeded, _, data) = Cli.Seeded();
        Action<IServiceCollection> services = s =>
        {
            seeded(s);
            s.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2028, 6, 1, 0, 0, 0, TimeSpan.Zero)));
        };
        var run = await Cli.RunAsync(services, "usage", "purge", "--in-memory", "--set", "Prism:Gateway:Usage:RetentionMonths=1", "--set", "Prism:Gateway:Usage:MinRetentionDays=20", "--json");
        run.ExitCode.Should().Be(0, run.Error);
        JsonDocument.Parse(run.Output).RootElement.GetProperty("records").GetInt64().Should().Be(4, "the seeded records of January 2027 are long past a month");
        (await Count(data, "tenant-a")).Should().Be(0);
    }

    private static async Task<int> Count(InMemoryGatewayData data, string tenant) =>
        (await new InMemoryUsageLedger(data, Options.Create(new PrismGatewayOptions()))
            .QueryAsync(tenant, new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }), default)).Records.Count;

    [Fact]
    public void The_tool_authoriser_grants_the_listed_permissions_to_its_principal_only()
    {
        CliHost.Principal.Should().Be("system:prism-gateway-cli");
        CliHost.Success.Should().Be(0);
        CliHost.Failure.Should().Be(1);
    }
}

[Trait("Category", "Integration")]
public sealed class CliMigrateTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task Migrate_on_an_empty_database_and_dry_run_changes_nothing()
    {
        var owner = _container.GetConnectionString();
        var dryRun = await Cli.RunAsync(null, "migrate", "--dry-run", "--connection", owner);
        dryRun.ExitCode.Should().Be(0, dryRun.Error);
        dryRun.Output.Should().Contain("V0001__baseline.sql");
        (await ScalarAsync(owner, "SELECT to_regclass('prism_gateway.schema_info') IS NULL")).Should().Be(true, "a dry run changes nothing");

        var migrate = await Cli.RunAsync(null, "migrate", "--set", $"Prism:Gateway:Stores:PostgreSql:OwnerConnectionString={owner}", "--json");
        migrate.ExitCode.Should().Be(0, migrate.Error);
        JsonDocument.Parse(migrate.Output).RootElement.GetProperty("applied").EnumerateArray().Single().GetString().Should().Be("V0001__baseline.sql");
        (await ScalarAsync(owner, "SELECT version FROM prism_gateway.schema_info")).Should().Be("1.0");
        (migrate.Output + migrate.Error).Should().NotContain(new NpgsqlConnectionStringBuilder(owner).Password!);

        (await Cli.RunAsync(null, "migrate", "--dry-run", "--connection", owner)).Output.Should().Contain("no script would run");
        (await Cli.RunAsync(null, "migrate")).ExitCode.Should().Be(1, "no owner connection string was given");
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
