using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Prism.Gateway.Stores.PostgreSql;

/// <summary><c>Prism:Gateway:Stores:PostgreSql</c> (design 05, section 6).</summary>
public sealed class PostgreSqlStoreOptions
{
    /// <summary>The section.</summary>
    public const string SectionName = "Prism:Gateway:Stores:PostgreSql";

    /// <summary>The application role's connection string. Required unless the host registers an <see cref="NpgsqlDataSource"/>.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>The timeout of every command.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Permits a connection that does not ask for TLS with verification of the server.</summary>
    public bool AllowInsecureTransport { get; set; }

    /// <summary>Refuse to start when the role can bypass row-level security. On by default.</summary>
    public bool RefuseBypassRls { get; set; } = true;

    /// <summary>Check the schema version at start-up. On by default.</summary>
    public bool CheckSchemaAtStartup { get; set; } = true;

    /// <summary>Read the sums of days that ended more than 24 hours ago from the daily roll-up (design 04, section 7). On by default.</summary>
    public bool SumsFromRollup { get; set; } = true;
}

/// <summary>Validates the options at start-up, with the key and the fix (GW-EXT-5). TLS to the database with verification of the server is required unless
/// allowed (design 06, section 8), for the connection string and for an <see cref="NpgsqlDataSource"/> the host registers alike.</summary>
/// <param name="hostSource">The data source the host registered, which the stores then use in place of the connection string.</param>
internal sealed class PostgreSqlStoreOptionsValidator(NpgsqlDataSource? hostSource = null) : IValidateOptions<PostgreSqlStoreOptions>
{
    public ValidateOptionsResult Validate(string? name, PostgreSqlStoreOptions options)
    {
        var errors = new List<string>();
        var key = PostgreSqlStoreOptions.SectionName;
        var connectionString = hostSource?.ConnectionString ?? options.ConnectionString;
        var what = hostSource is null ? $"`{key}:ConnectionString`" : "The NpgsqlDataSource that the host registered";
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add($"`{key}:ConnectionString` is not set. Set the application role's connection string, or register an NpgsqlDataSource.");
        }
        else
        {
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(connectionString);
                if (!options.AllowInsecureTransport && builder.SslMode is not (SslMode.VerifyFull or SslMode.VerifyCA))
                {
                    errors.Add($"{what} does not ask for TLS with verification of the server (SSL Mode is {builder.SslMode}). Set 'SSL Mode=VerifyFull', or set `{key}:AllowInsecureTransport` to true.");
                }
            }
            catch (ArgumentException ex)
            {
                errors.Add($"{what} cannot be read: {ex.Message.Split('.')[0]}. Correct the connection string.");
            }
        }

        if (options.CommandTimeout <= TimeSpan.Zero)
        {
            errors.Add($"`{key}:CommandTimeout` is {options.CommandTimeout}. Use a duration greater than zero.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>The data source of the stores.</summary>
public sealed class GatewayDataSource(NpgsqlDataSource dataSource, IOptions<PostgreSqlStoreOptions> options)
{
    /// <summary>The data source.</summary>
    public NpgsqlDataSource DataSource { get; } = dataSource;

    /// <summary>The command timeout, in seconds.</summary>
    public int CommandTimeoutSeconds { get; } = (int)Math.Ceiling((options?.Value.CommandTimeout ?? TimeSpan.FromSeconds(10)).TotalSeconds);

    /// <summary>Whether sums read the daily roll-up for days that ended more than 24 hours ago.</summary>
    public bool SumsFromRollup { get; } = options?.Value.SumsFromRollup ?? true;
}

/// <summary>The only way a store reaches the database (design 05, section 5; GW-TEN-4): a pooled connection for one tenant, or for the management or
/// system scope. Every batch it makes begins with <c>CALL prism_gateway.enter_session</c>, which sets <c>prism.tenant_id</c> and <c>prism.scope</c> for
/// that batch's transaction only, so the setting and the statements travel in one round trip (design 05, section 9). Outside an explicit transaction a
/// batch is a transaction of its own, which the server ends at the batch's end; work that must span batches calls <see cref="BeginAsync"/>.</summary>
public sealed class TenantSession : IAsyncDisposable
{
    private const string Enter = "CALL prism_gateway.enter_session($1, $2)";
    private readonly int _timeout;
    private readonly string _tenant;
    private readonly string _scope;

    private TenantSession(NpgsqlConnection connection, string? tenant, string? scope, int timeout)
    {
        Connection = connection;
        _tenant = tenant ?? string.Empty;
        _scope = scope ?? string.Empty;
        _timeout = timeout;
    }

    /// <summary>The connection.</summary>
    public NpgsqlConnection Connection { get; }

    /// <summary>The explicit transaction, once <see cref="BeginAsync"/> began one.</summary>
    public NpgsqlTransaction? Transaction { get; private set; }

    /// <summary>Opens a session for one tenant.</summary>
    /// <param name="source">The data source.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The session.</returns>
    public static ValueTask<TenantSession> ForTenantAsync(GatewayDataSource source, string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return OpenAsync(source, tenant, null, ct);
    }

    /// <summary>Opens a session that reads across tenants, for the management reader (scope <c>management</c>) or a background service (<c>system</c>).</summary>
    internal static ValueTask<TenantSession> ForScopeAsync(GatewayDataSource source, string scope, CancellationToken ct) => OpenAsync(source, null, scope, ct);

    private static async ValueTask<TenantSession> OpenAsync(GatewayDataSource source, string? tenant, string? scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            return new TenantSession(await source.DataSource.OpenConnectionAsync(ct), tenant, scope, source.CommandTimeoutSeconds);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            throw new GatewayUnavailableException("The gateway's database could not be reached. A retry can succeed.", ex);
        }
    }

    /// <summary>A batch of one statement, after the session's setting.</summary>
    /// <param name="sql">The SQL, with positional parameters.</param>
    /// <param name="parameters">The values.</param>
    /// <returns>The batch; its reader starts at the statement's results.</returns>
    public NpgsqlBatch Command(string sql, params object?[] parameters) => Batch((sql, parameters));

    /// <summary>A batch of statements, after the session's setting, that the server runs as one transaction unless <see cref="BeginAsync"/> began one.</summary>
    /// <param name="statements">The statements, each with its positional parameters.</param>
    /// <returns>The batch; its reader starts at the first statement that returns rows.</returns>
    public NpgsqlBatch Batch(params (string Sql, object?[] Parameters)[] statements)
    {
        ArgumentNullException.ThrowIfNull(statements);
        var batch = new NpgsqlBatch(Connection, Transaction) { Timeout = _timeout };
        var enter = new NpgsqlBatchCommand(Enter);
        enter.Parameters.Add(new NpgsqlParameter { Value = _tenant });
        enter.Parameters.Add(new NpgsqlParameter { Value = _scope });
        batch.BatchCommands.Add(enter);
        foreach (var (sql, parameters) in statements)
        {
            var command = new NpgsqlBatchCommand(sql);
            foreach (var value in parameters ?? [])
            {
                command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value ?? DBNull.Value });
            }

            batch.BatchCommands.Add(command);
        }

        return batch;
    }

    /// <summary>Begins an explicit transaction for work that spans batches; its <c>BEGIN</c> travels with the next batch.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    public async Task BeginAsync(CancellationToken ct) => Transaction ??= await Connection.BeginTransactionAsync(ct);

    /// <summary>Commits the explicit transaction, if one was begun.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    public Task CommitAsync(CancellationToken ct) => Transaction?.CommitAsync(ct) ?? Task.CompletedTask;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Transaction is not null)
        {
            await Transaction.DisposeAsync();
        }

        await Connection.DisposeAsync();
    }
}

/// <summary>Runs a store operation and reports the failure of the database as <see cref="GatewayUnavailableException"/>; a driver's exception never escapes.</summary>
internal static class Db
{
    public static async ValueTask<T> RunAsync<T>(GatewayDataSource source, string tenant, Func<TenantSession, ValueTask<T>> work, CancellationToken ct)
    {
        await using var session = await TenantSession.ForTenantAsync(source, tenant, ct);
        return await RunAsync(session, work, ct);
    }

    public static async ValueTask<T> RunScopeAsync<T>(GatewayDataSource source, string scope, Func<TenantSession, ValueTask<T>> work, CancellationToken ct)
    {
        await using var session = await TenantSession.ForScopeAsync(source, scope, ct);
        return await RunAsync(session, work, ct);
    }

    private static async ValueTask<T> RunAsync<T>(TenantSession session, Func<TenantSession, ValueTask<T>> work, CancellationToken ct)
    {
        try
        {
            var result = await work(session);
            await session.CommitAsync(ct);
            return result;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            throw new GatewayUnavailableException("The gateway's database refused the operation. A retry can succeed.", ex);
        }
    }
}

/// <summary>A migration script of the embedded set.</summary>
/// <param name="Number">Its number.</param>
/// <param name="Name">Its file name.</param>
/// <param name="Sql">Its text.</param>
/// <param name="Checksum">The SHA-256 of its text.</param>
public sealed record MigrationScript(int Number, string Name, string Sql, string Checksum);

/// <summary>The result of a migration run.</summary>
/// <param name="Applied">The scripts applied, in order.</param>
/// <param name="PartitionsCreated">Monthly partitions created.</param>
/// <param name="Version">The schema version reached.</param>
public sealed record MigrationResult(IReadOnlyList<string> Applied, int PartitionsCreated, string Version);

/// <summary>Applies the embedded migration set under the owner role (design 05, section 6): in order, each in a transaction of its own that also moves
/// <c>schema_info</c>, under an advisory lock, with a checksum check; then the monthly partitions for the next 24 months. Safe to run again.</summary>
public sealed partial class GatewayMigrator
{
    /// <summary>The schema version this release needs and understands.</summary>
    public const string SchemaVersion = "1.0";

    /// <summary>The major version of the schema.</summary>
    public const int SchemaMajor = 1;

    private const long AdvisoryLockKey = 0x7072_6973_6d67_7731; // "prismgw1"

    [GeneratedRegex(@"^V(?<n>\d{4})__(?<name>[a-z0-9_]+)\.sql$")]
    private static partial Regex ScriptName();

    /// <summary>The embedded migration set, in order.</summary>
    /// <returns>The scripts.</returns>
    public static IReadOnlyList<MigrationScript> Scripts()
    {
        var assembly = typeof(GatewayMigrator).Assembly;
        const string prefix = "Prism.Gateway.Stores.PostgreSql.Migrations.";
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .Select(n =>
            {
                var file = n[prefix.Length..];
                var match = ScriptName().Match(file);
                using var reader = new StreamReader(assembly.GetManifestResourceStream(n)!, Encoding.UTF8);
                var sql = reader.ReadToEnd().ReplaceLineEndings("\n");
                return new MigrationScript(int.Parse(match.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture), file, sql,
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
            })
            .OrderBy(s => s.Number).ToList();
    }

    /// <summary>The scripts that a database lacks, without applying them.</summary>
    /// <param name="ownerConnectionString">The owner's connection string.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The pending scripts.</returns>
    public static async Task<IReadOnlyList<MigrationScript>> PendingAsync(string ownerConnectionString, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(ownerConnectionString);
        await connection.OpenAsync(ct);
        var applied = await AppliedAsync(connection, null, ct);
        return Scripts().Where(s => !applied.ContainsKey(s.Number)).ToList();
    }

    /// <summary>Applies every pending script and creates the partitions.</summary>
    /// <param name="ownerConnectionString">The owner's connection string.</param>
    /// <param name="now">The present, for the partitions.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>What was applied.</returns>
    /// <exception cref="GatewayConfigurationException">An applied script was changed.</exception>
    public static async Task<MigrationResult> MigrateAsync(string ownerConnectionString, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(ownerConnectionString);
        await connection.OpenAsync(ct);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_lock($1)", connection))
        {
            lockCommand.Parameters.Add(new NpgsqlParameter { Value = AdvisoryLockKey });
            await lockCommand.ExecuteNonQueryAsync(ct);
        }

        try
        {
            var applied = await AppliedAsync(connection, null, ct);
            var done = new List<string>();
            foreach (var script in Scripts())
            {
                if (applied.TryGetValue(script.Number, out var checksum))
                {
                    if (!string.Equals(checksum, script.Checksum, StringComparison.Ordinal))
                    {
                        throw new GatewayConfigurationException(
                            $"The migration script {script.Name} was changed after it was applied (checksum {checksum[..12]} in the database, {script.Checksum[..12]} in the package). A released script is immutable: restore it, and add a new script.");
                    }

                    continue;
                }

                await using var transaction = await connection.BeginTransactionAsync(ct);
                await using (var run = new NpgsqlCommand(script.Sql, connection, transaction))
                {
                    await run.ExecuteNonQueryAsync(ct);
                }

                await using (var history = new NpgsqlCommand("INSERT INTO prism_gateway.schema_history (script, name, checksum, applied_at) VALUES ($1, $2, $3, $4)", connection, transaction))
                {
                    history.Parameters.Add(new NpgsqlParameter { Value = script.Number });
                    history.Parameters.Add(new NpgsqlParameter { Value = script.Name });
                    history.Parameters.Add(new NpgsqlParameter { Value = script.Checksum });
                    history.Parameters.Add(new NpgsqlParameter { Value = now });
                    await history.ExecuteNonQueryAsync(ct);
                }

                await using (var info = new NpgsqlCommand("""
                    INSERT INTO prism_gateway.schema_info (component, version, script, applied_at, applied_by) VALUES ('prism_gateway', $1, $2, $3, current_user)
                    ON CONFLICT (component) DO UPDATE SET version = EXCLUDED.version, script = EXCLUDED.script, applied_at = EXCLUDED.applied_at, applied_by = EXCLUDED.applied_by
                    """, connection, transaction))
                {
                    info.Parameters.Add(new NpgsqlParameter { Value = SchemaVersion });
                    info.Parameters.Add(new NpgsqlParameter { Value = script.Number });
                    info.Parameters.Add(new NpgsqlParameter { Value = now });
                    await info.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(ct);
                done.Add(script.Name);
            }

            await using var partitions = new NpgsqlCommand("SELECT prism_gateway.ensure_partitions($1, 24)", connection);
            partitions.Parameters.Add(new NpgsqlParameter { Value = DateOnly.FromDateTime(now.UtcDateTime) });
            var created = Convert.ToInt32(await partitions.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
            return new MigrationResult(done, created, SchemaVersion);
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
            unlock.Parameters.Add(new NpgsqlParameter { Value = AdvisoryLockKey });
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>The statements of a script that a minor release may not hold, because the release before still reads what they remove or rename
    /// (expand and contract, design 05 section 6). Such a change belongs to the next major version.</summary>
    /// <param name="script">The script.</param>
    /// <returns>The destructive statements; empty when the script only adds.</returns>
    public static IReadOnlyList<string> FindDestructive(MigrationScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var sql = LineComment().Replace(script.Sql, string.Empty);
        return DestructiveStatement().Matches(sql).Select(m => Regex.Replace(m.Value.Trim(), @"\s+", " ")).ToList();
    }

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"\b(DROP\s+(TABLE|COLUMN|SCHEMA|VIEW|TYPE|FUNCTION|INDEX)\b[^;]*|RENAME\b[^;]*|ALTER\s+COLUMN\s+\w+\s+(SET\s+DATA\s+)?TYPE\b[^;]*|TRUNCATE\b[^;]*)", RegexOptions.IgnoreCase)]
    private static partial Regex DestructiveStatement();

    /// <summary>Drops the monthly partitions of <c>usage_records</c> that lie wholly before a month, as the owner (design 05, section 8). A dropped partition
    /// leaves no dead rows behind. Safe to run again.</summary>
    /// <param name="ownerConnectionString">The owner's connection string.</param>
    /// <param name="keepFrom">A day in the first month to keep; partitions of earlier months are dropped.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>The partitions dropped.</returns>
    public static async Task<IReadOnlyList<string>> DropExpiredPartitionsAsync(string ownerConnectionString, DateOnly keepFrom, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(ownerConnectionString);
        await connection.OpenAsync(ct);
        var names = new List<string>();
        await using (var list = new NpgsqlCommand("""
            SELECT c.relname, pg_get_expr(c.relpartbound, c.oid) FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = 'prism_gateway.usage_records'::regclass ORDER BY 1
            """, connection))
        {
            await using var reader = await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                // FOR VALUES FROM ('2026-01-01 00:00:00+00') TO ('2026-02-01 00:00:00+00')
                var bound = PartitionUpperBound().Match(reader.GetString(1));
                if (bound.Success && DateOnly.ParseExact(bound.Groups["to"].Value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) <= new DateOnly(keepFrom.Year, keepFrom.Month, 1))
                {
                    names.Add(reader.GetString(0));
                }
            }
        }

        foreach (var name in names)
        {
            await using var drop = new NpgsqlCommand($"DROP TABLE prism_gateway.\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"", connection);
            await drop.ExecuteNonQueryAsync(ct);
        }

        return names;
    }

    [GeneratedRegex(@"TO \('(?<to>\d{4}-\d{2}-\d{2})")]
    private static partial Regex PartitionUpperBound();

    private static async Task<Dictionary<int, string>> AppliedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        await using var exists = new NpgsqlCommand("SELECT to_regclass('prism_gateway.schema_history') IS NOT NULL", connection, transaction);
        if (await exists.ExecuteScalarAsync(ct) is not true)
        {
            return [];
        }

        var applied = new Dictionary<int, string>();
        await using var command = new NpgsqlCommand("SELECT script, checksum FROM prism_gateway.schema_history", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            applied[reader.GetInt32(0)] = reader.GetString(1);
        }

        return applied;
    }
}

/// <summary>Refuses to start against a schema this release does not support, or with a role that can bypass row-level security (design 05, section 6).</summary>
public sealed class SchemaGuard(GatewayDataSource source, IOptions<PostgreSqlStoreOptions> options) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.CheckSchemaAtStartup)
        {
            return;
        }

        try
        {
            await CheckAsync(source, options.Value.RefuseBypassRls, cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException)
        {
            throw new GatewayUnavailableException("The gateway's database could not be reached at start-up, so its schema could not be checked. Check the connection string and that the database is up.", ex);
        }
    }

    /// <summary>Checks the schema version and the role.</summary>
    /// <param name="source">The data source.</param>
    /// <param name="refuseBypassRls">Whether a role that can bypass row-level security is refused.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>A task.</returns>
    /// <exception cref="GatewayConfigurationException">The schema or the role is not acceptable; the message names the fix.</exception>
    public static async Task CheckAsync(GatewayDataSource source, bool refuseBypassRls, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        await using var connection = await source.DataSource.OpenConnectionAsync(ct);
        await using (var role = new NpgsqlCommand("SELECT rolbypassrls OR rolsuper FROM pg_roles WHERE rolname = current_user", connection))
        {
            if (refuseBypassRls && await role.ExecuteScalarAsync(ct) is true)
            {
                throw new GatewayConfigurationException(
                    "The database role of the gateway can bypass row-level security. Connect with a role that is a member of prism_gateway_app and has neither BYPASSRLS nor SUPERUSER.");
            }
        }

        string? version = null;
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('prism_gateway.schema_info') IS NOT NULL", connection))
        {
            if (await exists.ExecuteScalarAsync(ct) is true)
            {
                await using var command = new NpgsqlCommand("SELECT version FROM prism_gateway.schema_info WHERE component = 'prism_gateway'", connection);
                version = await command.ExecuteScalarAsync(ct) as string;
            }
        }

        if (version is null)
        {
            throw new GatewayConfigurationException("The database has no prism_gateway schema. Run `prism-gateway migrate` with the owner's connection before starting the host.");
        }

        var parts = version.Split('.');
        var major = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
        var minor = parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
        var needMinor = int.Parse(GatewayMigrator.SchemaVersion.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture);
        if (major < GatewayMigrator.SchemaMajor)
        {
            throw new GatewayConfigurationException($"The prism_gateway schema is at version {version}, older than this release needs ({GatewayMigrator.SchemaVersion}). Run `prism-gateway migrate`.");
        }

        if (major > GatewayMigrator.SchemaMajor)
        {
            throw new GatewayConfigurationException($"The prism_gateway schema is at version {version}, of another major version than this release understands ({GatewayMigrator.SchemaVersion}). Upgrade the host, or run `prism-gateway migrate` of the matching release.");
        }

        if (minor < needMinor)
        {
            throw new GatewayConfigurationException($"The prism_gateway schema is at version {version}, older than this release needs ({GatewayMigrator.SchemaVersion}). Run `prism-gateway migrate`.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Recomputes <c>usage_daily</c> every <c>RollupInterval</c>, on one instance at a time under an advisory lock (design 04, section 7).</summary>
public sealed class UsageRollupService(GatewayDataSource source, TimeProvider time, ILogger<UsageRollupService> logger) : BackgroundService
{
    private const long LockKey = 0x7072_6973_6d72_6f6c; // "prismrol"

    /// <summary>The time a record may take from its <c>recorded_at</c> to its commit; a run leaves that much to the next one.</summary>
    internal static readonly TimeSpan CommitSlack = TimeSpan.FromMinutes(1);

    /// <summary>Runs one roll-up: every tenant and day with records recorded since the span the roll-up already covers (<c>rollup_state</c>), or
    /// since <paramref name="lookback"/> on the first run of a database. The covered span then moves to the start of this run, less a minute.</summary>
    /// <param name="lookback">How far the first run of a database looks back.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>The days recomputed.</returns>
    public async Task<int> RunOnceAsync(TimeSpan lookback, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        await using var connection = await source.DataSource.OpenConnectionAsync(ct);
        await using (var tryLock = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection))
        {
            tryLock.Parameters.Add(new NpgsqlParameter { Value = LockKey });
            if (await tryLock.ExecuteScalarAsync(ct) is not true)
            {
                return 0;
            }
        }

        try
        {
            var state = await Db.RunScopeAsync(source, "system", async session => await ReadStateAsync(session, ct), ct);
            var since = state?.CoveredUntil ?? started - lookback - CommitSlack;
            var pairs = await Db.RunScopeAsync(source, "system", async session =>
            {
                var list = new List<(string Tenant, DateOnly Day)>();
                await using var command = session.Command("SELECT DISTINCT tenant_id, (occurred_at AT TIME ZONE 'UTC')::date FROM prism_gateway.usage_records WHERE recorded_at >= $1", since);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    list.Add((reader.GetString(0), DateOnly.FromDateTime(reader.GetDateTime(1))));
                }

                return list;
            }, ct);
            foreach (var (tenant, day) in pairs)
            {
                await Db.RunAsync(source, tenant, async session =>
                {
                    // The delete and the insert in one batch, so in one transaction.
                    await using var command = session.Batch(
                        ("DELETE FROM prism_gateway.usage_daily WHERE tenant_id = $1 AND day = $2", [tenant, day]),
                        ("""
                        INSERT INTO prism_gateway.usage_daily (tenant_id, day, kind, connection, provider, model, feature, outcome, currency, calls, attempts,
                            input_tokens, output_tokens, cached_input_tokens, cache_write_tokens, reasoning_tokens, units, duration_ms, cost, updated_at)
                        SELECT tenant_id, $2, kind, connection, provider, model, feature, outcome, coalesce(currency, ''), count(*), sum(attempts),
                            sum(input_tokens), sum(output_tokens), sum(cached_input_tokens), sum(cache_write_tokens), sum(reasoning_tokens), sum(units), sum(duration_ms),
                            sum(cost), $3
                        FROM prism_gateway.usage_records
                        WHERE tenant_id = $1 AND occurred_at >= $4 AND occurred_at < $5
                        GROUP BY tenant_id, kind, connection, provider, model, feature, outcome, coalesce(currency, '')
                        """, [tenant, day, time.GetUtcNow(), Start(day).UtcDateTime, Start(day.AddDays(1)).UtcDateTime]));
                    await command.ExecuteNonQueryAsync(ct);
                    return 0;
                }, ct);
            }

            await Db.RunScopeAsync(source, "system", async session =>
            {
                await using var command = session.Command("""
                    INSERT INTO prism_gateway.rollup_state (id, first_since, covered_until) VALUES (1, $1, $2)
                    ON CONFLICT (id) DO UPDATE SET covered_until = greatest(prism_gateway.rollup_state.covered_until, excluded.covered_until)
                    """, since.UtcDateTime, (started - CommitSlack).UtcDateTime);
                return await command.ExecuteNonQueryAsync(ct);
            }, ct);
            return pairs.Count;
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
            unlock.Parameters.Add(new NpgsqlParameter { Value = LockKey });
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(TimeSpan.FromHours(48), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The usage roll-up failed; the next run covers the same records.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Reads the span the roll-up covers; null before the first run of a database.</summary>
    internal static async Task<(DateTimeOffset FirstSince, DateTimeOffset CoveredUntil)?> ReadStateAsync(TenantSession session, CancellationToken ct)
    {
        await using var command = session.Command("SELECT first_since, covered_until FROM prism_gateway.rollup_state WHERE id = 1");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? (new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero), new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero))
            : null;
    }

    internal static DateTimeOffset Start(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
