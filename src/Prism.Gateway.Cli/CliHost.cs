using System.CommandLine;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Hosting;
using Prism.Gateway.Lifecycle;
using Prism.Gateway.Management;
using Prism.Gateway.Storage;
using Prism.Gateway.Stores.PostgreSql;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Cli;

/// <summary>The <c>prism-gateway</c> tool (design 07, section 8). It reads the same configuration as a host and acts as the principal
/// <c>system:prism-gateway-cli</c>, with the operator's name from <c>--as</c> in every audit record. Operations go through
/// <see cref="IGatewayAdministration"/> and <see cref="IUsageReader"/>, so the same permissions and audit apply as for the library.
/// The tool's authoriser grants the permissions listed under <c>Prism:Gateway:Cli:Permissions</c>; when the key is absent it grants all seven.
/// PostgreSQL is the default store; <c>--in-memory</c> is for development and tests only.</summary>
public static class CliHost
{
    /// <summary>Success.</summary>
    public const int Success = 0;

    /// <summary>The operation failed.</summary>
    public const int Failure = 1;

    /// <summary>The command line was not valid.</summary>
    public const int InvalidUsage = 2;

    /// <summary>The principal the tool acts as.</summary>
    public const string Principal = "system:prism-gateway-cli";

    /// <summary>Runs the tool.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="output">Where results go.</param>
    /// <param name="error">Where errors go.</param>
    /// <param name="configureServices">Changes to the services, after the tool's own; for tests.</param>
    /// <returns>The exit code: 0 success, 1 failure, 2 invalid usage.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Action<IServiceCollection>? configureServices = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var commands = new Commands(output, error, configureServices);
        var root = commands.Build();
        var parse = root.Parse(args);
        if (parse.Errors.Count > 0)
        {
            foreach (var message in parse.Errors)
            {
                await error.WriteLineAsync(message.Message);
            }

            await error.WriteLineAsync("Run 'prism-gateway --help' for usage.");
            return InvalidUsage;
        }

        return await parse.InvokeAsync(new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false }, CancellationToken.None);
    }

    /// <summary>The commands and their actions.</summary>
    private sealed class Commands(TextWriter output, TextWriter error, Action<IServiceCollection>? configureServices)
    {
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly Option<bool> _json = new("--json") { Description = "Write the result as JSON, for a script.", Recursive = true };
        private readonly Option<string?> _as = new("--as") { Description = "The operator's name, recorded in the audit record.", Recursive = true };
        private readonly Option<FileInfo?> _config = new("--config") { Description = "A JSON configuration file; environment variables apply over it.", Recursive = true };
        private readonly Option<string[]> _set = new("--set") { Description = "A configuration value, key=value; repeatable.", Recursive = true, AllowMultipleArgumentsPerToken = false };
        private readonly Option<bool> _inMemory = new("--in-memory") { Description = "Use the in-memory stores, for development and tests only. The default is PostgreSQL.", Recursive = true };

        public RootCommand Build()
        {
            var root = new RootCommand("Operate Prism Gateway: migrate, check connections, list models, report usage, explain configuration, export and delete tenants.");
            foreach (var option in new Option[] { _json, _as, _config, _set, _inMemory })
            {
                root.Add(option);
            }

            root.Add(Migrate());
            root.Add(Connections());
            root.Add(Models());
            root.Add(Usage());
            root.Add(ConfigCommand());
            root.Add(Tenants());
            return root;
        }

        private Command Migrate()
        {
            var dryRun = new Option<bool>("--dry-run") { Description = "Print the scripts that would run, and change nothing." };
            var connection = new Option<string?>("--connection") { Description = "The owner role's connection string; otherwise Prism:Gateway:Stores:PostgreSql:OwnerConnectionString." };
            var command = new Command("migrate", "Apply the pending migrations of the prism_gateway schema under the owner role, and create the monthly partitions.") { dryRun, connection };
            command.SetAction((parse, ct) => Guard(parse, async () =>
            {
                var configuration = BuildConfiguration(parse);
                var owner = parse.GetValue(connection) ?? configuration["Prism:Gateway:Stores:PostgreSql:OwnerConnectionString"];
                if (string.IsNullOrWhiteSpace(owner))
                {
                    await error.WriteLineAsync("No owner connection string. Pass --connection, or set Prism:Gateway:Stores:PostgreSql:OwnerConnectionString.");
                    return Failure;
                }

                if (parse.GetValue(dryRun))
                {
                    var pending = await GatewayMigrator.PendingAsync(owner, ct);
                    await WriteAsync(parse, new { pending = pending.Select(p => p.Name).ToList(), dryRun = true },
                        pending.Count == 0 ? "The schema is current; no script would run." : "Would apply:" + Environment.NewLine + string.Join(Environment.NewLine, pending.Select(p => "  " + p.Name)));
                    return Success;
                }

                var result = await GatewayMigrator.MigrateAsync(owner, TimeProvider.System.GetUtcNow(), ct);
                await WriteAsync(parse, new { applied = result.Applied, partitionsCreated = result.PartitionsCreated, version = result.Version },
                    $"Schema version {result.Version}. Applied {result.Applied.Count} script(s){(result.Applied.Count > 0 ? ": " + string.Join(", ", result.Applied) : string.Empty)}. Created {result.PartitionsCreated} partition(s).");
                return Success;
            }));
            return command;
        }

        private Command Connections()
        {
            var name = new Argument<string>("name") { Description = "The connection." };
            var tenant = new Option<string>("--tenant") { Description = "The tenant whose connection and credential are checked.", DefaultValueFactory = _ => GatewayTenants.Default };
            var check = new Command("check", "Check that a connection is reachable and its credential is accepted. No prompt is sent.") { name, tenant };
            check.SetAction((parse, ct) => WithGateway(parse, async (services, caller) =>
            {
                var result = await services.GetRequiredService<IGatewayAdministration>().CheckConnectionAsync(caller, parse.GetRequiredValue(tenant), parse.GetRequiredValue(name), ct);
                await WriteAsync(parse, result, $"{result.Connection}: reachable {Yes(result.Reachable)}, authenticated {Yes(result.Authenticated)}" +
                    (result.ModelsFound is { } n ? $", {n} model(s)" : string.Empty) + (result.ErrorCode is { } code ? $", {code}: {result.Detail}" : string.Empty) +
                    $" ({result.Duration.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms)");
                return result.Reachable && result.Authenticated ? Success : Failure;
            }));
            return new Command("connections", "Connections.") { check };
        }

        private Command Models()
        {
            var connection = new Argument<string>("connection") { Description = "The connection." };
            var tenant = new Option<string>("--tenant") { Description = "The tenant.", DefaultValueFactory = _ => GatewayTenants.Default };
            var list = new Command("list", "The models of a connection with their descriptors.") { connection, tenant };
            list.SetAction((parse, ct) => WithGateway(parse, async (services, _) =>
            {
                var models = await services.GetRequiredService<IModelCatalogue>().ListModelsAsync(parse.GetRequiredValue(tenant), parse.GetRequiredValue(connection), ct);
                var rows = models.Select(m => new[]
                {
                    m.Reference.ToString(), m.Kind.ToString(), m.Capabilities.ToString(), Number(m.ContextWindow), Number(m.MaxOutputTokens), Number(m.EmbeddingDimensions),
                }).ToList();
                await WriteAsync(parse, models.Select(m => new { model = m.Reference.ToString(), kind = m.Kind.ToString(), capabilities = m.Capabilities.ToString(), m.ContextWindow, m.MaxOutputTokens, m.EmbeddingDimensions }),
                    Table(["model", "kind", "capabilities", "context", "output", "dimensions"], rows));
                return Success;
            }));
            return new Command("models", "Models.") { list };
        }

        private Command Usage()
        {
            var from = new Option<DateOnly>("--from") { Description = "The first day, in UTC.", Required = true };
            var to = new Option<DateOnly>("--to") { Description = "The day after the last, in UTC (exclusive).", Required = true };
            var tenant = new Option<string?>("--tenant") { Description = "The tenant; without it the report spans tenants." };
            var by = new Option<string>("--by") { Description = "Dimensions, separated by commas: tenant, day, kind, connection, model, feature, outcome, user, session, run, agent, resource.", DefaultValueFactory = _ => "model" };
            var format = new Option<string>("--format") { Description = "table, csv or json.", DefaultValueFactory = _ => "table" };
            format.AcceptOnlyFromAmong("table", "csv", "json");
            var report = new Command("report", "Sums of usage from the ledger.") { from, to, tenant, by, format };
            report.SetAction((parse, ct) => WithGateway(parse, async (services, caller) =>
            {
                var dimensions = new List<UsageDimension>();
                foreach (var part in parse.GetRequiredValue(by).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!Enum.TryParse<UsageDimension>(part, ignoreCase: true, out var dimension))
                    {
                        await error.WriteLineAsync($"'{part}' is not a dimension. Use: {string.Join(", ", Enum.GetNames<UsageDimension>().Select(n => n.ToLowerInvariant()))}.");
                        return InvalidUsage;
                    }

                    dimensions.Add(dimension);
                }

                var filter = new UsageFilter { From = Start(parse.GetValue(from)), To = Start(parse.GetValue(to)) };
                var reader = services.GetRequiredService<IUsageReader>();
                var sums = parse.GetValue(tenant) is { } id
                    ? await reader.SumAsync(caller, id, new UsageSumQuery(filter, dimensions), ct)
                    : await reader.SumAllTenantsAsync(caller, new UsageSumQuery(filter, dimensions), ct);
                var headers = dimensions.Select(d => d.ToString().ToLowerInvariant()).Concat(["calls", "input_tokens", "output_tokens", "cost", "currency", "unpriced_calls"]).ToList();
                var rows = sums.Select(s => dimensions.Select(d => s.Group[d]).Concat(
                [
                    Number(s.Calls), Number(s.InputTokens), Number(s.OutputTokens), s.Cost?.ToString(CultureInfo.InvariantCulture) ?? "unknown", s.Currency ?? string.Empty, Number(s.UnpricedCalls),
                ]).ToArray()).ToList();
                var chosen = parse.GetValue(_json) ? "json" : parse.GetRequiredValue(format);
                var text = chosen switch
                {
                    "csv" => Csv(headers, rows),
                    "json" => JsonSerializer.Serialize(sums.Select(s => new
                    {
                        group = s.Group.ToDictionary(g => g.Key.ToString().ToLowerInvariant(), g => g.Value), s.Calls, s.Attempts, s.InputTokens, s.OutputTokens, s.CachedInputTokens,
                        s.CacheWriteTokens, s.ReasoningTokens, s.Units, cost = s.Cost?.ToString(CultureInfo.InvariantCulture), s.Currency, s.UnpricedCalls,
                    }), Json),
                    _ => Table(headers, rows),
                };
                await output.WriteLineAsync(text);
                return Success;
            }));
            var ownerConnection = new Option<string?>("--connection")
            {
                Description = "The owner role's connection string, to drop the monthly partitions past the deployment's retention; otherwise Prism:Gateway:Stores:PostgreSql:OwnerConnectionString. Without it, rows are deleted tenant by tenant.",
            };
            var purge = new Command("purge", "Remove usage records, daily rows and counters past their retention.") { ownerConnection };
            purge.SetAction((parse, ct) => WithGateway(parse, async (services, _) =>
            {
                IReadOnlyList<string> dropped = [];
                var owner = parse.GetValue(ownerConnection) ?? BuildConfiguration(parse)["Prism:Gateway:Stores:PostgreSql:OwnerConnectionString"];
                if (!parse.GetValue(_inMemory) && !string.IsNullOrWhiteSpace(owner))
                {
                    // Whole months past the deployment's period go first, as one catalogue change each (design 05, section 8).
                    var months = services.GetRequiredService<IOptions<PrismGatewayOptions>>().Value.Usage.RetentionMonths;
                    var now = services.GetService<TimeProvider>()?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
                    dropped = await GatewayMigrator.DropExpiredPartitionsAsync(owner, DateOnly.FromDateTime(now.AddMonths(-months).UtcDateTime), ct);
                }

                var (tenants, removed) = await PurgeAsync(services, ct);
                await WriteAsync(parse, new { partitionsDropped = dropped, tenants, records = removed.Records, dailyRows = removed.DailyRows, counters = removed.Counters },
                    $"Dropped {dropped.Count} partition(s). Purged {tenants} tenant(s): {removed.Records} record(s), {removed.DailyRows} daily row(s), {removed.Counters} counter(s).");
                return Success;
            }));
            return new Command("usage", "Usage.") { report, purge };
        }

        private Command ConfigCommand()
        {
            var explain = new Command("explain", "Validate the configuration and print each value set, with its source, and each error with its fix. No secret is printed.");
            explain.SetAction((parse, ct) => Guard(parse, async () =>
            {
                var configuration = BuildConfiguration(parse);
                var values = new List<(string Key, string Value, string Source)>();
                foreach (var (key, value) in configuration.AsEnumerable().Where(kv => kv.Value is not null && kv.Key.StartsWith("Prism:Gateway:", StringComparison.OrdinalIgnoreCase)).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    values.Add((key, IsSecret(key) ? "***" : value!, SourceOf(configuration, key)));
                }

                var errors = new List<string>();
                using (var services = BuildServices(parse, configuration))
                {
                    try
                    {
                        _ = services.GetRequiredService<IOptions<PrismGatewayOptions>>().Value;
                    }
                    catch (GatewayConfigurationException ex)
                    {
                        errors.AddRange(ex.Errors);
                    }

                    if (!parse.GetValue(_inMemory))
                    {
                        try
                        {
                            _ = services.GetRequiredService<IOptions<PostgreSqlStoreOptions>>().Value;
                        }
                        catch (OptionsValidationException ex)
                        {
                            errors.AddRange(ex.Failures);
                        }
                    }
                }

                errors = errors.Select(e => MaskSecrets(e, configuration)).ToList();
                if (parse.GetValue(_json))
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(new { values = values.Select(v => new { key = v.Key, value = v.Value, source = v.Source }), errors }, Json));
                }
                else
                {
                    foreach (var (key, value, source) in values)
                    {
                        await output.WriteLineAsync($"{key} = {value}    ({source})");
                    }

                    await output.WriteLineAsync(values.Count == 0 ? "No value under Prism:Gateway: is set; every setting has its default." : "Settings not listed have their defaults.");
                    foreach (var message in errors)
                    {
                        await output.WriteLineAsync("error: " + message);
                    }

                    await output.WriteLineAsync(errors.Count == 0 ? "The configuration is valid." : $"{errors.Count} error(s).");
                }

                return errors.Count == 0 ? Success : Failure;
            }));
            return new Command("config", "Configuration.") { explain };
        }

        private Command Tenants()
        {
            var exportId = new Argument<string>("tenant") { Description = "The tenant." };
            var folder = new Option<DirectoryInfo>("--out") { Description = "The folder that receives <tenant>.zip.", Required = true };
            var export = new Command("export", "Export all that the gateway holds for a tenant, as one ZIP archive.") { exportId, folder };
            export.SetAction((parse, ct) => WithGateway(parse, async (services, caller) =>
            {
                var tenant = parse.GetRequiredValue(exportId);
                var directory = parse.GetRequiredValue(folder);
                directory.Create();
                var path = Path.Combine(directory.FullName, tenant + ".zip");
                await using (var file = File.Create(path))
                {
                    await services.GetRequiredService<IGatewayAdministration>().ExportTenantAsync(caller, tenant, file, ct);
                }

                await WriteAsync(parse, new { tenant, archive = path }, $"Exported tenant '{tenant}' to {path}.");
                return Success;
            }));
            var deleteId = new Argument<string>("tenant") { Description = "The tenant." };
            var delete = new Command("delete", "Delete all that the gateway holds for a tenant.") { deleteId };
            delete.SetAction((parse, ct) => WithGateway(parse, async (services, caller) =>
            {
                var tenant = parse.GetRequiredValue(deleteId);
                var removed = await services.GetRequiredService<IGatewayAdministration>().DeleteTenantAsync(caller, tenant, ct);
                await WriteAsync(parse, new { tenant, settingsVersions = removed.SettingsVersions, records = removed.Usage.Records, dailyRows = removed.Usage.DailyRows, counters = removed.Usage.Counters },
                    $"Deleted tenant '{tenant}': {removed.SettingsVersions} settings version(s), {removed.Usage.Records} record(s), {removed.Usage.DailyRows} daily row(s), {removed.Usage.Counters} counter(s).");
                return Success;
            }));
            return new Command("tenants", "Tenants.") { export, delete };
        }

        private async Task<int> WithGateway(ParseResult parse, Func<ServiceProvider, ClaimsPrincipal, Task<int>> action) => await Guard(parse, async () =>
        {
            var configuration = BuildConfiguration(parse);
            await using var services = BuildServices(parse, configuration);
            _ = services.GetRequiredService<IOptions<PrismGatewayOptions>>().Value; // every configuration error at once, before anything runs
            return await action(services, Caller(parse.GetValue(_as)));
        });

        private async Task<int> Guard(ParseResult parse, Func<Task<int>> action)
        {
            try
            {
                return await action();
            }
            catch (GatewayConfigurationException ex)
            {
                foreach (var message in ex.Errors)
                {
                    await error.WriteLineAsync("error: " + message);
                }

                return Failure;
            }
            catch (OptionsValidationException ex)
            {
                foreach (var message in ex.Failures)
                {
                    await error.WriteLineAsync("error: " + message);
                }

                return Failure;
            }
            catch (ModelException ex)
            {
                await error.WriteLineAsync($"error: {ex.Code}: {SecretMasker.Mask(ex.Message)}");
                return Failure;
            }
            catch (ArgumentException ex)
            {
                await error.WriteLineAsync("error: " + SecretMasker.Mask(ex.Message));
                return InvalidUsage;
            }
            catch (Exception ex) when (ex is Npgsql.NpgsqlException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                await error.WriteLineAsync($"error: {ex.GetType().Name}: {SecretMasker.Mask(ex.Message)}");
                return Failure;
            }
            finally
            {
                _ = parse;
            }
        }

        private IConfigurationRoot BuildConfiguration(ParseResult parse)
        {
            var builder = new ConfigurationBuilder();
            if (parse.GetValue(_config) is { } file)
            {
                builder.AddJsonFile(file.FullName, optional: false, reloadOnChange: false);
            }

            builder.AddEnvironmentVariables();
            var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in parse.GetValue(_set) ?? [])
            {
                var at = pair.IndexOf('=', StringComparison.Ordinal);
                if (at <= 0)
                {
                    throw new ArgumentException($"'--set {pair}' is not key=value.");
                }

                overrides[pair[..at]] = pair[(at + 1)..];
            }

            builder.AddInMemoryCollection(overrides);
            return builder.Build();
        }

        private ServiceProvider BuildServices(ParseResult parse, IConfiguration configuration)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(configuration);
            services.AddSingleton(new CliOperator(parse.GetValue(_as)));
            var gateway = services.AddPrismGateway(configuration).AddAnthropic().AddOpenAI().AddOllama()
                .UseAuthorizer<CliAuthorizer>()
                .UseAuditSink<OperatorAuditSink>();
            if (!parse.GetValue(_inMemory))
            {
                gateway.AddPostgreSqlStores(configuration);
            }

            configureServices?.Invoke(services);
            return services.BuildServiceProvider();
        }

        private static async Task<(int Tenants, UsageRemoval Removed)> PurgeAsync(IServiceProvider services, CancellationToken ct)
        {
            UsageRetention? retention = null;
            try
            {
                retention = services.GetService<UsageRetention>();
            }
            catch (InvalidOperationException)
            {
                // The core's registration cannot construct the service (its constructor is internal); the cut-offs are computed here instead.
            }

            if (retention is not null)
            {
                var run = await retention.RunOnceAsync(ct);
                return (run.Tenants, run.Removed);
            }

            var options = services.GetRequiredService<IOptions<PrismGatewayOptions>>().Value.Usage;
            var directory = services.GetService<ITenantDirectory>();
            var ledger = services.GetRequiredService<IUsageLedger>();
            var settings = services.GetService<ITenantSettingsStore>();
            var now = services.GetService<TimeProvider>()?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
            var tenants = directory is null ? [] : await directory.ListTenantsAsync(ct);
            long records = 0, daily = 0, counters = 0;
            foreach (var tenant in tenants)
            {
                var cut = now.AddMonths(-options.RetentionMonths);
                if (settings is not null && (await settings.GetAsync(tenant, null, ct))?.Settings.RetentionDays is { } days)
                {
                    var tenantCut = now.AddDays(-Math.Clamp(days, options.MinRetentionDays, options.RetentionMonths * 31));
                    cut = tenantCut > cut ? tenantCut : cut;
                }

                var removed = await ledger.PurgeAsync(tenant, cut, DateOnly.FromDateTime(now.AddMonths(-options.DailyRetentionMonths).UtcDateTime), ct);
                records += removed.Records;
                daily += removed.DailyRows;
                counters += removed.Counters;
            }

            return (tenants.Count, new UsageRemoval(records, daily, counters));
        }

        private async Task WriteAsync(ParseResult parse, object json, string text) =>
            await output.WriteLineAsync(parse.GetValue(_json) ? JsonSerializer.Serialize(json, Json) : text);

        private static ClaimsPrincipal Caller(string? operatorName)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, Principal), new("prism.actor_kind", "service") };
            if (!string.IsNullOrWhiteSpace(operatorName))
            {
                claims.Add(new Claim(CliOperator.ClaimType, operatorName));
            }

            return new ClaimsPrincipal(new ClaimsIdentity(claims, "prism-gateway-cli"));
        }

        private static bool IsSecret(string key) =>
            key.StartsWith("Prism:Gateway:Secrets:", StringComparison.OrdinalIgnoreCase) || key.Contains("ConnectionString", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Password", StringComparison.OrdinalIgnoreCase) || key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase);

        private static string MaskSecrets(string message, IConfiguration configuration)
        {
            foreach (var (key, value) in configuration.AsEnumerable())
            {
                if (value is { Length: >= 4 } && IsSecret(key))
                {
                    message = message.Replace(value, "***", StringComparison.Ordinal);
                }
            }

            return SecretMasker.Mask(message);
        }

        private static string SourceOf(IConfigurationRoot configuration, string key)
        {
            foreach (var provider in configuration.Providers.Reverse())
            {
                if (provider.TryGet(key, out _))
                {
                    return provider switch
                    {
                        Microsoft.Extensions.Configuration.Json.JsonConfigurationProvider json => "file " + json.Source.Path,
                        Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationProvider => "environment",
                        _ => "command line (--set)",
                    };
                }
            }

            return "default";
        }

        private static DateTimeOffset Start(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        private static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        private static string Yes(bool value) => value ? "yes" : "no";

        private static string Table(List<string> headers, List<string[]> rows)
        {
            var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
            var text = new StringBuilder();
            text.AppendLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))).TrimEnd());
            text.AppendLine(string.Join("  ", widths.Select(w => new string('-', w))));
            foreach (var row in rows)
            {
                text.AppendLine(string.Join("  ", row.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
            }

            return text.ToString().TrimEnd();
        }

        private static string Csv(List<string> headers, List<string[]> rows)
        {
            static string Cell(string value) => value.IndexOfAny([',', '"', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
            var text = new StringBuilder();
            text.AppendLine(string.Join(",", headers.Select(Cell)));
            foreach (var row in rows)
            {
                text.AppendLine(string.Join(",", row.Select(Cell)));
            }

            return text.ToString().TrimEnd();
        }
    }
}

/// <summary>The operator named by <c>--as</c>.</summary>
/// <param name="Name">The name, or null.</param>
internal sealed record CliOperator(string? Name)
{
    public const string ClaimType = "prism.operator";
}

/// <summary>The tool's authoriser: grants the permissions listed under <c>Prism:Gateway:Cli:Permissions</c>, and all seven when the key is absent.
/// The deployment decides what its operators may do by what it grants the tool's principal.</summary>
internal sealed class CliAuthorizer(IConfiguration configuration) : IGatewayAuthorizer
{
    private readonly HashSet<string> _granted = configuration.GetSection("Prism:Gateway:Cli:Permissions").Get<string[]>() is { } listed
        ? new HashSet<string>(listed, StringComparer.Ordinal)
        : new HashSet<string>(GatewayPermissions.All, StringComparer.Ordinal);

    public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
        ValueTask.FromResult(caller?.FindFirst(ClaimTypes.NameIdentifier)?.Value == CliHost.Principal && _granted.Contains(permission));
}

/// <summary>Writes audit records through the default logging sink, with the operator's name from <c>--as</c> in their details.</summary>
internal sealed class OperatorAuditSink(Microsoft.Extensions.Logging.ILoggerFactory loggers, CliOperator @operator) : IGatewayAuditSink
{
    private readonly Audit.LoggingAuditSink _inner = new(loggers);

    public ValueTask WriteAsync(GatewayAuditRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (@operator.Name is { } name)
        {
            record = record with { Details = new Dictionary<string, string>(record.Details) { ["operator"] = name } };
        }

        return _inner.WriteAsync(record, ct);
    }
}
