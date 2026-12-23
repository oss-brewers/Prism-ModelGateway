using System.Data.Common;
using System.Globalization;
using AwesomeAssertions;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;
using Xunit;

namespace Prism.Gateway.Conformance;

/// <summary>Two tenants with data of the same shape in every store (WP-4.4): a record with shared tag values, quota limits, and a settings version each.</summary>
/// <param name="TenantA">The tenant whose argument the suites pass.</param>
/// <param name="TenantB">The tenant whose data must stay out of reach.</param>
/// <param name="RecordOfB">B's record, whose identifiers the suites try with A's argument.</param>
public sealed record TwoTenantSeed(string TenantA, string TenantB, UsageRecord RecordOfB)
{
    /// <summary>Seeds the two tenants.</summary>
    /// <param name="stores">The stores under test.</param>
    /// <returns>The tenants and B's record.</returns>
    public static async Task<TwoTenantSeed> SeedAsync(StoreSet stores)
    {
        ArgumentNullException.ThrowIfNull(stores);
        var a = StoreFixtures.Tenant("tenant-a");
        var b = StoreFixtures.Tenant("tenant-b");
        foreach (var tenant in new[] { a, b })
        {
            await stores.Ledger.AppendAsync(tenant, [StoreFixtures.Record(tenant, StoreFixtures.Now, tags: new ModelCallTags { SessionId = "shared-session", UserId = "shared-user" })], default);
            await stores.Quotas.SetLimitsAsync(tenant, new TenantQuotas { TokensPerDay = tenant == a ? 111 : 222 }, "seed", default);
            await stores.Settings.UpdateAsync(tenant, new TenantModelSettings { RetentionDays = tenant == a ? 40 : 50 }, 0, "seed", default);
        }

        var bRecord = (await stores.Ledger.QueryAsync(b, new UsageQuery(StoreFixtures.All), default)).Records.Single();
        return new TwoTenantSeed(a, b, bRecord);
    }
}

/// <summary>The shape of one table, read from a PostgreSQL catalogue.</summary>
/// <param name="Name">The table.</param>
/// <param name="TenantFirstInKey">Whether <c>tenant_id</c> is the first column of its primary key.</param>
/// <param name="RowSecurityEnabled">Whether row-level security is enabled.</param>
/// <param name="RowSecurityForced">Whether row-level security is forced, so that it holds for the table's owner too.</param>
/// <param name="PolicyCommands">The command of each policy (<c>SELECT</c>, <c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c> or <c>ALL</c>), in order.</param>
public sealed record TableShape(string Name, bool TenantFirstInKey, bool RowSecurityEnabled, bool RowSecurityForced, IReadOnlyList<string> PolicyCommands);

/// <summary>Reads the catalogue of a PostgreSQL schema (WP-4.4): which tables have the tenant first in their key, forced row-level security and four
/// policies, and whether the connected role can bypass row-level security. It works on any open <see cref="DbConnection"/> to PostgreSQL.</summary>
public static class SchemaInspector
{
    private static readonly string[] FourCommands = ["DELETE", "INSERT", "SELECT", "UPDATE"];

    /// <summary>The tables of a schema: ordinary and partitioned tables, not their partitions.</summary>
    /// <param name="connection">An open connection.</param>
    /// <param name="schema">The schema.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The tables, by name.</returns>
    public static async Task<IReadOnlyList<TableShape>> InspectAsync(DbConnection connection, string schema, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.relname,
                coalesce((SELECT a.attname = 'tenant_id' FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
                          WHERE i.indrelid = c.oid AND i.indisprimary), false),
                c.relrowsecurity, c.relforcerowsecurity,
                coalesce((SELECT string_agg(p.cmd, ',' ORDER BY p.cmd) FROM pg_policies p WHERE p.schemaname = n.nspname AND p.tablename = c.relname), '')
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            ORDER BY 1
            """;
        AddParameter(command, schema);
        var tables = new List<TableShape>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var commands = reader.GetString(4);
            tables.Add(new TableShape(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3),
                commands.Length == 0 ? [] : commands.Split(',')));
        }

        return tables;
    }

    /// <summary>What is wrong with the tenant-owned tables, each problem a sentence that names the table; empty when every table is guarded.</summary>
    /// <param name="tables">The tables, from <see cref="InspectAsync"/>.</param>
    /// <param name="exempt">Tables that hold no tenant's data, such as <c>schema_info</c>.</param>
    /// <returns>The problems.</returns>
    public static IReadOnlyList<string> FindProblems(IEnumerable<TableShape> tables, IEnumerable<string> exempt)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var skip = new HashSet<string>(exempt ?? [], StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var table in tables.Where(t => !skip.Contains(t.Name)))
        {
            if (!table.TenantFirstInKey)
            {
                problems.Add($"{table.Name}: tenant_id is not the first column of its primary key");
            }

            if (!table.RowSecurityEnabled)
            {
                problems.Add($"{table.Name}: row-level security is not enabled");
            }

            if (!table.RowSecurityForced)
            {
                problems.Add($"{table.Name}: row-level security is not forced");
            }

            if (!table.PolicyCommands.Order(StringComparer.Ordinal).SequenceEqual(FourCommands))
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{table.Name}: has {table.PolicyCommands.Count} policies ({string.Join(", ", table.PolicyCommands)}), not one each for SELECT, INSERT, UPDATE and DELETE"));
            }
        }

        return problems;
    }

    /// <summary>Whether the connected role can bypass row-level security: it has <c>BYPASSRLS</c> or is a superuser.</summary>
    /// <param name="connection">An open connection.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>True when it can.</returns>
    public static async Task<bool> CanBypassRowSecurityAsync(DbConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT rolbypassrls OR rolsuper FROM pg_roles WHERE rolname = current_user";
        return await command.ExecuteScalarAsync(ct) is true;
    }

    internal static void AddParameter(DbCommand command, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}

/// <summary><c>TCK-GATEWAY-TENANCY</c> through SQL, for a database adapter on PostgreSQL (design 10, section 7.5): under the application role, a statement
/// with tenant A's session setting reaches only A's rows on every table, and one with no setting reaches nothing; the schema has the tenant first in every
/// key, forced row-level security and four policies; the role cannot bypass row-level security or change the schema. Derive one class and supply the
/// stores and a connection of the application role.</summary>
public abstract class DatabaseTenancyConformance
{
    /// <summary>Makes the stores under test, on the database that <see cref="OpenApplicationConnectionAsync"/> reaches.</summary>
    /// <returns>The stores.</returns>
    protected abstract ValueTask<StoreSet> CreateStoresAsync();

    /// <summary>Opens a connection of the application role to the stores' database.</summary>
    /// <returns>The open connection.</returns>
    protected abstract ValueTask<DbConnection> OpenApplicationConnectionAsync();

    /// <summary>The schema of the stores.</summary>
    protected virtual string Schema => "prism_gateway";

    /// <summary>The tables that hold no tenant's data.</summary>
    protected virtual IReadOnlyCollection<string> ExemptTables => ["schema_info", "schema_history"];

    /// <summary>Seeds two tenants; an adapter whose stores fill a table only later, such as a roll-up, fills it here too, so that every table holds
    /// rows of both.</summary>
    /// <param name="stores">The stores.</param>
    /// <returns>The seed.</returns>
    protected virtual async ValueTask<TwoTenantSeed> SeedAsync(StoreSet stores) => await TwoTenantSeed.SeedAsync(stores);

    /// <summary>Sets the tenant of the session for the transaction only.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="tenant">The tenant.</param>
    /// <returns>A task.</returns>
    protected virtual async Task SetTenantAsync(DbConnection connection, DbTransaction transaction, string tenant)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT set_config('prism.tenant_id', $1, true)";
        SchemaInspector.AddParameter(command, tenant);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every tenant-owned table answers a <c>SELECT</c> without a <c>WHERE</c> clause with the rows of the session's tenant only.</summary>
    [Fact]
    public async Task A_select_without_a_where_clause_returns_only_the_session_tenants_rows_on_every_table()
    {
        var seed = await SeedAsync(await CreateStoresAsync());
        await using var connection = await OpenApplicationConnectionAsync();
        foreach (var table in await TenantTablesAsync(connection))
        {
            (await TenantsSeenAsync(connection, table, seed.TenantA)).Should().Equal([seed.TenantA], $"tenant A's session reads only A's rows of {table}");
            (await TenantsSeenAsync(connection, table, seed.TenantB)).Should().Equal([seed.TenantB], $"the seed put B's rows in {table}, and B's session reads only those");
        }
    }

    /// <summary>With A's session setting, an insert for B fails, and an update or a delete of B's rows fails or changes nothing.</summary>
    [Fact]
    public async Task With_tenant_As_setting_writes_to_tenant_Bs_rows_fail_or_change_nothing()
    {
        var seed = await SeedAsync(await CreateStoresAsync());
        await using var connection = await OpenApplicationConnectionAsync();
        foreach (var table in await TenantTablesAsync(connection))
        {
            var row = await ReadRowAsync(connection, table, seed.TenantA);
            row.Should().NotBeNull($"the seed put A's rows in {table}");
            (await TryAsync(connection, seed.TenantA, InsertCopy(table, row!, seed.TenantB))).Refusal.Should().Be(InsufficientPrivilege,
                $"an insert of B's row into {table} under A's setting is refused by row-level security or the role's privileges");
            ((await TryAsync(connection, seed.TenantA, ($"UPDATE {Qualified(table)} SET tenant_id = tenant_id WHERE tenant_id = $1", [seed.TenantB]))).Rows ?? 0).Should().Be(0,
                $"an update of B's rows of {table} under A's setting fails or changes nothing");
            ((await TryAsync(connection, seed.TenantA, ($"DELETE FROM {Qualified(table)} WHERE tenant_id = $1", [seed.TenantB]))).Rows ?? 0).Should().Be(0,
                $"a delete of B's rows of {table} under A's setting fails or changes nothing");
            ((await TryAsync(connection, seed.TenantA, ($"UPDATE {Qualified(table)} SET tenant_id = $1 WHERE tenant_id = $2", [seed.TenantB, seed.TenantA]))).Rows ?? 0).Should().Be(0,
                $"moving A's rows of {table} to B fails");
        }
    }

    /// <summary>With no session setting, a <c>SELECT</c> returns nothing and an insert fails, on every table.</summary>
    [Fact]
    public async Task With_no_session_setting_nothing_is_returned_and_nothing_is_written()
    {
        var seed = await SeedAsync(await CreateStoresAsync());
        await using var connection = await OpenApplicationConnectionAsync();
        foreach (var table in await TenantTablesAsync(connection))
        {
            var row = await ReadRowAsync(connection, table, seed.TenantA);
            row.Should().NotBeNull($"the seed put A's rows in {table}");
            (await TryAsync(connection, null, ($"SELECT count(*) FROM {Qualified(table)}", []), scalar: true)).Rows.Should().Be(0, $"{table} shows no row without a setting");
            (await TryAsync(connection, null, InsertCopy(table, row!, StoreFixtures.Tenant("no-setting")))).Refusal.Should().Be(InsufficientPrivilege,
                $"an insert into {table} without a setting is refused by row-level security or the role's privileges");
        }
    }

    /// <summary>Every tenant-owned table has <c>tenant_id</c> first in its key, row-level security enabled and forced, and four policies.</summary>
    [Fact]
    public async Task Every_tenant_table_has_the_tenant_first_in_its_key_forced_row_level_security_and_four_policies()
    {
        await using var connection = await OpenApplicationConnectionAsync();
        var tables = await SchemaInspector.InspectAsync(connection, Schema, default);
        tables.Should().NotBeEmpty();
        SchemaInspector.FindProblems(tables, ExemptTables).Should().BeEmpty();
    }

    /// <summary>The application role cannot bypass row-level security, create a table, or turn row-level security off.</summary>
    [Fact]
    public async Task The_application_role_cannot_bypass_row_level_security_or_change_the_schema()
    {
        await using var connection = await OpenApplicationConnectionAsync();
        (await SchemaInspector.CanBypassRowSecurityAsync(connection, default)).Should().BeFalse("the application role has neither BYPASSRLS nor SUPERUSER");
        var table = (await TenantTablesAsync(connection))[0];
        (await TryAsync(connection, null, ($"CREATE TABLE {Qualified("tck_intruder")} (id int)", []))).Refusal.Should().NotBeNull("the application role cannot create a table");
        (await TryAsync(connection, null, ($"ALTER TABLE {Qualified(table)} DISABLE ROW LEVEL SECURITY", []))).Refusal.Should().NotBeNull("the application role cannot turn row-level security off");
    }

    private async Task<List<string>> TenantTablesAsync(DbConnection connection) =>
        [.. (await SchemaInspector.InspectAsync(connection, Schema, default)).Select(t => t.Name).Where(t => !ExemptTables.Contains(t))];

    private string Qualified(string table) => $"\"{Schema}\".\"{table}\"";

    private async Task<List<string>> TenantsSeenAsync(DbConnection connection, string table, string tenant)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await SetTenantAsync(connection, transaction, tenant);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT DISTINCT tenant_id FROM {Qualified(table)}";
        var tenants = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tenants.Add(reader.GetString(0));
            }
        }

        await transaction.RollbackAsync();
        return tenants;
    }

    // One row of the tenant, as (column, type, value), read under the tenant's own setting.
    private async Task<List<(string Column, string Type, object Value)>?> ReadRowAsync(DbConnection connection, string table, string tenant)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await SetTenantAsync(connection, transaction, tenant);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT a.attname, format_type(a.atttypid, a.atttypmod) FROM pg_attribute a
            WHERE a.attrelid = ($1 || '.' || $2)::regclass AND a.attnum > 0 AND NOT a.attisdropped AND a.attgenerated = '' ORDER BY a.attnum
            """;
        SchemaInspector.AddParameter(command, $"\"{Schema}\"");
        SchemaInspector.AddParameter(command, $"\"{table}\"");
        var columns = new List<(string Name, string Type)>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                columns.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = $"SELECT {string.Join(", ", columns.Select(c => $"\"{c.Name}\"::text"))} FROM {Qualified(table)} LIMIT 1";
        List<(string, string, object)>? row = null;
        await using (var reader = await select.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                row = [.. columns.Select((c, i) => (c.Name, c.Type, reader.IsDBNull(i) ? (object)DBNull.Value : reader.GetString(i)))];
            }
        }

        await transaction.RollbackAsync();
        return row;
    }

    private (string Sql, object?[] Parameters) InsertCopy(string table, List<(string Column, string Type, object Value)> row, string tenant) =>
        ($"INSERT INTO {Qualified(table)} ({string.Join(", ", row.Select(c => $"\"{c.Column}\""))}) VALUES ({string.Join(", ", row.Select((c, i) => $"${i + 1}::{c.Type}"))})",
            [.. row.Select(c => c.Column == "tenant_id" ? tenant : c.Value)]);

    private const string InsufficientPrivilege = "42501";

    // Runs one statement in a transaction of its own that is rolled back, under the tenant's setting or none. Returns the rows it changed, or the
    // scalar it read; or, when the database refused it, the SQLSTATE of the refusal.
    private async Task<(long? Rows, string? Refusal)> TryAsync(DbConnection connection, string? tenant, (string Sql, object?[] Parameters) statement, bool scalar = false)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            if (tenant is not null)
            {
                await SetTenantAsync(connection, transaction, tenant);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = statement.Sql;
            foreach (var value in statement.Parameters)
            {
                SchemaInspector.AddParameter(command, value);
            }

            return (scalar ? Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) : await command.ExecuteNonQueryAsync(), null);
        }
        catch (DbException ex)
        {
            return (null, ex.SqlState ?? "refused");
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }
}
