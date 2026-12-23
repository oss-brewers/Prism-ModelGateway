# 05 — Data Design

> **Revised 2026-12-23:** section 1, the table `schema_history`; section 8, how the server package sends an export ([implementation/STATUS.md](../implementation/STATUS.md), section 4). Also: section 1, the eighth table `rollup_state`; section 6, destructive scripts are found by `GatewayMigrator.FindDestructive` and held off by `RollingUpgradeTests`, and a reader refuses a newer `format_version`; section 7, the in-memory ledger's eviction; section 8, `usage purge --connection` drops partitions.

This document specifies what Prism Gateway stores, where, and under which rules: the store interfaces, the PostgreSQL schema `prism_gateway`, how tenants are kept apart in the database, migrations and upgrades, the in-memory implementations, and how data is retained, deleted, exported and backed up. It satisfies section 7.9 of the [requirements](../requirements/system-requirements.md), and the data side of GW-TEN-4, GW-TEN-6, GW-USE-4 and GW-USE-9.

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations. Every number in this document is a proposal, to be confirmed against a prototype.

## 1. What is stored

The gateway keeps three things, each behind a store interface (GW-STO-1): the ledger of usage records with the quota counters, the limits of each tenant's quotas, and each tenant's settings. It keeps no prompt, no response, no credential and no audit record.

![The tables of the schema prism_gateway: usage records, the daily roll-up, quotas, quota usage, tenant settings and schema information](images/data-model.svg)

*Figure 1. The tables of `prism_gateway`.*

| Table | Holds | Tenant-owned | Behind |
|---|---|---|---|
| `usage_records` | One row for each model call that reached a provider. Partitioned by month | yes | `IUsageLedger` |
| `usage_daily` | Sums of a tenant's usage for a day, by model and feature. Derived from `usage_records` | yes | `IUsageLedger` |
| `quotas` | The limits that the operator has assigned to a tenant | yes | `IQuotaStore` |
| `quota_usage` | A tenant's counters: tokens and cost used in a day and in a month | yes | `IUsageLedger` writes it, `IQuotaStore` reads it |
| `tenant_settings` | Every version of a tenant's `TenantModelSettings` | yes | `ITenantSettingsStore` |
| `rollup_state` | One row: the span the daily roll-up covers, `first_since` to `covered_until`. Sums read `usage_daily` only inside it ([04](04-usage-cost-and-quotas.md), section 7) | no | `UsageRollupService` writes it, the ledger's sums read it |
| `schema_info` | The version of the schema | no | The migrator and the start-up check |
| `schema_history` | Each applied script, with its checksum, so that a changed script stops the migrator | no | The migrator |

There is no table of tenants. A tenant exists for the gateway from its first request, with the deployment's defaults, and the host owns the list of its tenants ([06](06-tenancy-and-security.md), section 4).

A deployment has one ledger: one `usage_records` table, in one schema, in one database, whichever product made a call and whichever process recorded it (GW-USE-4).

## 2. Conventions

| Topic | Rule |
|---|---|
| Schema | Every table is in the schema `prism_gateway`, in the database that the other Prism products use. The suite gives each component one schema in one database (GW-STO-2) |
| Naming | `snake_case`, plural table names |
| Tenant column | Every tenant-owned table has `tenant_id text not null`, with the `C` collation, first in its primary key and in every index that a tenant's query uses. A check constraint keeps it from being empty |
| Identifiers | A usage record's id is a version 7 UUID that the application makes, so that ids sort by time and the database generates nothing. It is stored as `uuid`. A tag is the consumer's own string and is stored as `text` |
| Timestamps | `timestamptz`, in UTC, taken from the host's `TimeProvider`, never from the database clock. A day or a month is a `date` in UTC |
| Enumerations | Short text values under a check constraint |
| Cost | `numeric(18,6)`. A counter of cost or tokens is `numeric(24,6)`, so that one column type serves both kinds of counter |
| Token counts | `bigint` |
| Structured values | `jsonb`, with a `format_version` column beside it that states the format that wrote it. Keys are in snake case |
| Foreign keys | None. The tables are joined by the tenant and by time, the roll-up is derived, and nothing refers to a table of another product |
| Large tables | `usage_records` is range-partitioned by month on `occurred_at` |
| No content | No column holds a prompt, a response or a credential. Settings hold references to secrets, never secrets ([06](06-tenancy-and-security.md), section 6) |

## 3. Store interfaces

Every operation of every store interface takes the tenant as a required argument. No store interface offers an operation that reads or writes across tenants, except `IGatewayManagementReader`, which needs a scope that the authorisation service alone can make (GW-TEN-4, GW-TEN-8).

```csharp
namespace Prism.Gateway.Storage;

public interface IUsageLedger
{
    // Writes the records of one tenant and adds their amounts to that tenant's quota counters, in one transaction.
    // A record whose id the ledger already holds is skipped, and is not counted again.
    ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct);
    ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct);                    // keyset pages, newest first
    ValueTask<IReadOnlyList<UsageSum>> SumAsync(string tenant, UsageSumQuery query, CancellationToken ct);
    ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct);               // forgetting; returns the records changed
    ValueTask<UsageRemoval> PurgeAsync(string tenant, DateTimeOffset recordsBefore, DateOnly dailyBefore, CancellationToken ct);
    ValueTask<UsageRemoval> DeleteTenantAsync(string tenant, CancellationToken ct);                            // records, roll-up rows and counters
    ValueTask ExportTenantAsync(string tenant, TenantExportWriter writer, CancellationToken ct);               // one file for each table it owns
}

public readonly record struct AppendResult(int Appended, int AlreadyPresent);
public readonly record struct UsageRemoval(long Records, long DailyRows, long Counters);

public interface IQuotaStore
{
    ValueTask<TenantQuotas?> GetLimitsAsync(string tenant, CancellationToken ct);                              // null: nothing is assigned
    ValueTask SetLimitsAsync(string tenant, TenantQuotas limits, string changedBy, CancellationToken ct);      // replaces the assignment
    // The assigned limits and the four counters of the day and the month that hold `at`, in one round trip.
    ValueTask<QuotaSnapshot> GetUsageAsync(string tenant, DateTimeOffset at, CancellationToken ct);
    // Sets the warning mark of a counter where none is set. True for the one caller that set it.
    ValueTask<bool> MarkWarnedAsync(string tenant, QuotaKind kind, DateOnly periodStart, DateTimeOffset at, CancellationToken ct);
}

public sealed record QuotaSnapshot(TenantQuotas Limits, IReadOnlyList<QuotaCounter> Counters, DateTimeOffset ReadAt);
public sealed record QuotaCounter(QuotaKind Kind, DateOnly PeriodStart, decimal Used, DateTimeOffset? WarnedAt);

public interface ITenantSettingsStore
{
    ValueTask<TenantSettingsVersion?> GetAsync(string tenant, int? version, CancellationToken ct);             // null version: the current one
    // Writes version expectedVersion + 1. Refused when the current version is not expectedVersion; 0 means no settings yet.
    ValueTask<TenantSettingsVersion> UpdateAsync(string tenant, TenantModelSettings settings, int expectedVersion,
        string changedBy, CancellationToken ct);
    ValueTask<IReadOnlyList<TenantSettingsVersionInfo>> ListVersionsAsync(string tenant, int limit, CancellationToken ct);   // newest first
    ValueTask<int> DeleteAsync(string tenant, CancellationToken ct);                                           // every version; returns how many
}

public sealed record TenantSettingsVersion(string Tenant, int Version, TenantModelSettings Settings, string ChangedBy, DateTimeOffset ChangedAt);
public sealed record TenantSettingsVersionInfo(int Version, string ChangedBy, DateTimeOffset ChangedAt);

// Optional, beside ITenantSettingsStore: tells a process that a tenant's settings changed in any process (GW-TEN-7).
public interface ITenantSettingsChanges
{
    IDisposable Subscribe(Action<string> onTenantChanged);
}

// The only interface that reads across tenants. A GatewayManagementScope has an internal constructor. The authorisation
// service makes one after it has checked gateway.usage.read_all_tenants and written the audit record (GW-TEN-8).
public interface IGatewayManagementReader
{
    ValueTask<IReadOnlyList<UsageSum>> SumAsync(GatewayManagementScope scope, UsageSumQuery query, CancellationToken ct);
}

public abstract class TenantExportWriter                                                                      // section 8
{
    public abstract ValueTask<Stream> OpenFileAsync(string name, CancellationToken ct);
}
```

`UsageRecord`, the query types and `UsageTagFilter` are specified in [04](04-usage-cost-and-quotas.md), sections 2, 7 and 11. `TenantModelSettings` is specified in [06](06-tenancy-and-security.md), section 2.

| Rule | Detail |
|---|---|
| The tenant is explicit | A member takes the tenant as text and refuses an empty one. No implementation reads a tenant from an ambient place |
| A set | The ledger and the quota store of one package work on the same counters, so they are registered together. `AddPostgreSqlStores` registers the three stores, the management reader and the change notification. A third party's adapter implements all of them |
| Asynchronous and cancellable | Every member takes a cancellation token as its last parameter (GW-PLT-7) |
| Errors | A store reports the failure of its service as `GatewayUnavailableException`, and a stale write of settings as `GatewayConfigurationException` with the code `settings.version_conflict`. It never lets a driver's exception escape |
| No retry inside | A store does not retry. The flush retries an append, and a quota read is not retried within a call ([04](04-usage-cost-and-quotas.md), sections 5 and 9) |
| Thread safety | A store is a singleton and is called from many calls at once |
| Sums are the adapter's business | `SumAsync` must be correct. How an adapter prepares sums is its own choice: the PostgreSQL ledger keeps the roll-up of section 4.2, and the in-memory ledger adds up its records |
| Conformance | Every adapter passes `TCK-GATEWAY-STORE` and `TCK-GATEWAY-TENANCY` ([10](10-test-strategy-and-conformance.md)) |

## 4. The schema

Every table but `rollup_state`, `schema_info` and `schema_history` is tenant-owned and carries the policies of section 5.

### 4.1 `usage_records`

| Column | Type | Notes |
|---|---|---|
| `tenant_id` | `text` | Key, first |
| `occurred_at` | `timestamptz` | Key, second. The partition key: when the call ended |
| `id` | `uuid` | Key, third. The record's id |
| `kind` | `text` | `chat`, `embedding` or `rerank` |
| `connection`, `provider`, `model` | `text` | |
| `input_tokens`, `output_tokens`, `cached_input_tokens`, `cache_write_tokens`, `reasoning_tokens`, `units` | `bigint` | Not null, 0 by default |
| `cost` | `numeric(18,6)` | Null when the model had no price. Never 0 for unknown |
| `currency`, `price_version` | `text` | `currency` is null when `cost` is |
| `outcome` | `text` | `succeeded`, `failed`, `cancelled` or `failed_over` |
| `error_code` | `text` | Null for a call that succeeded |
| `attempts` | `integer` | |
| `duration_ms` | `bigint` | |
| `feature`, `lane` | `text` | `lane` is `interactive` or `background` |
| `run_id`, `session_id`, `user_id`, `agent`, `resource_id` | `text` | The caller's tags. Null where not given |
| `step` | `integer` | Null where not given |
| `tags`, `format_version` | `jsonb`, `smallint` | The extra tags as one object. Null where there are none |
| `trace_id` | `text` | |
| `recorded_at` | `timestamptz` | When the row was appended |

| Aspect | Design |
|---|---|
| Primary key | (`tenant_id`, `occurred_at`, `id`). A partitioned table's key must hold the partition column. The id is unique by itself, and a record's time never changes, so a record that is appended twice meets its own row |
| Partitions | One for each month of `occurred_at`, named `usage_records_y2027m01`, and a default partition for a time that no month covers (section 6) |
| Indexes | The key serves a tenant's pages by time. Three partial indexes serve the tags: (`tenant_id`, `run_id`, `occurred_at`), (`tenant_id`, `session_id`, `occurred_at`) and (`tenant_id`, `user_id`, `occurred_at`), each where its tag is not null. A block-range index on `recorded_at` serves the roll-up's search for new rows, at almost no cost to an append |
| Append-only | The application role may insert and read. It may update the tag columns alone, by a column privilege, which is what forgetting needs. It may delete, which a tenant's deletion needs. It has no privilege to change an amount, a model, a time or an outcome, so a record cannot be rewritten (section 5) |
| No content | GW-USE-6. No column could hold a prompt or a response |

**An append** is one batch: one round trip and one transaction. The counters are increased by the rows that were in fact inserted, so a repeated append adds nothing.

```sql
SELECT set_config('prism.tenant_id', $1, true);

WITH inserted AS (
    INSERT INTO prism_gateway.usage_records (tenant_id, occurred_at, id, kind, connection, provider, model, …)
    SELECT $1, r.occurred_at, r.id, r.kind, r.connection, r.provider, r.model, …
    FROM unnest($3::timestamptz[], $4::uuid[], $5::text[], …) AS r (occurred_at, id, kind, …)
    ON CONFLICT (tenant_id, occurred_at, id) DO NOTHING
    RETURNING occurred_at, input_tokens + output_tokens AS tokens, cost
),
amounts AS (
    SELECT 'tokens_day' AS kind, (occurred_at AT TIME ZONE 'UTC')::date AS period_start, sum(tokens)::numeric AS used
      FROM inserted GROUP BY 2
    UNION ALL
    SELECT 'tokens_month', date_trunc('month', occurred_at AT TIME ZONE 'UTC')::date, sum(tokens)
      FROM inserted GROUP BY 2
    UNION ALL
    SELECT 'cost_day', (occurred_at AT TIME ZONE 'UTC')::date, sum(cost)
      FROM inserted WHERE cost IS NOT NULL GROUP BY 2
    UNION ALL
    SELECT 'cost_month', date_trunc('month', occurred_at AT TIME ZONE 'UTC')::date, sum(cost)
      FROM inserted WHERE cost IS NOT NULL GROUP BY 2
)
INSERT INTO prism_gateway.quota_usage (tenant_id, kind, period_start, used, updated_at)
SELECT $1, kind, period_start, used, $2 FROM amounts ORDER BY kind, period_start
ON CONFLICT (tenant_id, kind, period_start) DO UPDATE
    SET used = prism_gateway.quota_usage.used + EXCLUDED.used, updated_at = EXCLUDED.updated_at;
```

`$1` is the tenant and `$2` the time of the append, which is also the `recorded_at` of each row. The records travel as one array for each column.

The counters are written in the order of their key, so two instances that append for one tenant take the row locks in the same order. An append waits only for another append of the same tenant, for the length of one statement.

### 4.2 `usage_daily`

| Column | Type | Notes |
|---|---|---|
| `tenant_id`, `day` | `text`, `date` | Key. The day in UTC |
| `kind`, `connection`, `provider`, `model`, `feature`, `outcome` | `text` | Key |
| `currency` | `text` | Key, last. Empty for the group of records that have no cost |
| `calls`, `attempts`, `input_tokens`, `output_tokens`, `cached_input_tokens`, `cache_write_tokens`, `reasoning_tokens`, `units`, `duration_ms` | `bigint` | Sums |
| `cost` | `numeric(18,6)` | The sum of the group's costs. Null in the group with the empty currency |
| `updated_at` | `timestamptz` | |

| Aspect | Design |
|---|---|
| Primary key | The composite (`tenant_id`, `day`, `kind`, `connection`, `provider`, `model`, `feature`, `outcome`, `currency`). It leads with the tenant and the day, so a tenant's report for a range of days is one range scan |
| No tag | A row names no user, session or run. Forgetting does not touch it, and it can be kept longer than the records ([04](04-usage-cost-and-quotas.md), section 11) |
| Unknown cost stays unknown | Records without a cost are a group of their own, so a sum can count them apart and never adds them as zero (GW-USE-2) |
| Filled by | `UsageRollupService`, which ships in the PostgreSQL store package and runs every hour. For a tenant and a day it deletes the day's rows and inserts the day's groups again, in one transaction ([04](04-usage-cost-and-quotas.md), section 7) |
| Not the authority | The rows can be rebuilt from `usage_records` for as long as the records are kept |

### 4.3 `quotas`

| Column | Type | Notes |
|---|---|---|
| `tenant_id`, `kind` | `text` | Key. `kind` is `tokens_day`, `tokens_month`, `cost_day` or `cost_month` |
| `limit_value` | `numeric(24,6)` | Not null, not negative |
| `updated_at`, `updated_by` | `timestamptz`, `text` | |

A row is the operator's assignment of one limit to one tenant. Without a row the deployment's default applies. `SetLimitsAsync` writes a row for each value that is set and deletes the row of each value that is null, in one transaction. `SetLimitsAsync` with `TenantQuotas.None` removes the tenant's rows, which is how a tenant's deletion clears them.

### 4.4 `quota_usage`

| Column | Type | Notes |
|---|---|---|
| `tenant_id`, `kind`, `period_start` | `text`, `text`, `date` | Key. The kind names the period, so the first day of a month can be the start of a day and of a month without a clash |
| `used` | `numeric(24,6)` | Not null, 0 by default |
| `warned_at` | `timestamptz` | Set once in a period by `MarkWarnedAsync`: `UPDATE … SET warned_at = $4 WHERE … AND warned_at IS NULL`, and the caller that changed a row raises the warning |
| `updated_at` | `timestamptz` | |

A counter is written by an append and by nothing else, so it always equals the sum of the records that were appended for its period. `GetUsageAsync` reads the tenant's rows of `quotas` and the four rows of `quota_usage` for the day and the month of its argument, as one batch. A counter that has no row yet is reported as 0.

### 4.5 `tenant_settings`

| Column | Type | Notes |
|---|---|---|
| `tenant_id`, `version` | `text`, `integer` | Key. Versions start at 1 and have no gap |
| `settings`, `format_version` | `jsonb`, `smallint` | The `TenantModelSettings`, as written |
| `changed_by`, `changed_at` | `text`, `timestamptz` | |

| Aspect | Design |
|---|---|
| Versioned | Every change is a new row. The current settings are the row with the highest version. A row is never updated: the application role has no update privilege on this table |
| The expected version | `UpdateAsync` inserts version `expectedVersion + 1` only where the highest version is `expectedVersion`. Two writers with the same expected version meet on the primary key, and the second is told `settings.version_conflict` |
| Notification | The inserting transaction calls `pg_notify('prism_gateway_settings', tenant_id)`. Each process holds one connection that listens, and evicts the tenant's cached settings when it hears. The payload is the tenant's id and nothing else. A process that cannot listen, as behind a pooler in transaction mode, relies on the 30 second expiry of the cache ([06](06-tenancy-and-security.md), section 2) |
| What is stored | The settings as the caller wrote them, not the effective settings. The narrowing rule is applied on every read |
| Old versions | Stay until the tenant is deleted, so that a change can be traced to what was there before |

### 4.6 `schema_info`

| Column | Type | Notes |
|---|---|---|
| `component` | `text` | Key. `prism_gateway` |
| `version` | `text` | The schema's `major.minor` |
| `script` | `integer` | The number of the last migration script that was applied |
| `applied_at`, `applied_by` | `timestamptz`, `text` | |

It is not tenant-owned. The application role may read it and nothing else.

## 5. Tenancy in PostgreSQL

Isolation is enforced in the database as well as in code (GW-TEN-4). [06](06-tenancy-and-security.md), section 3 places this among the other layers.

**Roles.**

| Role | Owns | May | Used by |
|---|---|---|---|
| `prism_gateway_owner` | Every object of the schema | Change the schema; create and drop partitions; purge | The commands `prism-gateway migrate` and `prism-gateway usage purge`, or a suite migrator, and nothing else |
| `prism_gateway_app` | Nothing | On `usage_records`: select, insert and delete, and update of the tag columns alone. On `tenant_settings`: select, insert and delete. On `usage_daily`, `quotas` and `quota_usage`: select, insert, update and delete. On `schema_info`: select | Every host process |

The application role does not own the tables and has no `BYPASSRLS`, so it cannot pass a policy. It has no right to create or alter anything, so it cannot change the schema (GW-STO-3). A host that runs several Prism products in one process may connect with one login that is a member of each product's application role.

**The policy.** Every tenant-owned table has row-level security enabled and forced, with one policy for each command, and the grants that the role table states:

```sql
ALTER TABLE prism_gateway.usage_records ENABLE ROW LEVEL SECURITY;
ALTER TABLE prism_gateway.usage_records FORCE ROW LEVEL SECURITY;

CREATE POLICY tenant_select ON prism_gateway.usage_records FOR SELECT
    USING (tenant_id = current_setting('prism.tenant_id', true)
           OR current_setting('prism.scope', true) IN ('management', 'system'));
CREATE POLICY tenant_insert ON prism_gateway.usage_records FOR INSERT
    WITH CHECK (tenant_id = current_setting('prism.tenant_id', true));
CREATE POLICY tenant_update ON prism_gateway.usage_records FOR UPDATE
    USING (tenant_id = current_setting('prism.tenant_id', true))
    WITH CHECK (tenant_id = current_setting('prism.tenant_id', true));
CREATE POLICY tenant_delete ON prism_gateway.usage_records FOR DELETE
    USING (tenant_id = current_setting('prism.tenant_id', true));

GRANT SELECT, INSERT, DELETE ON prism_gateway.usage_records TO prism_gateway_app;
GRANT UPDATE (run_id, session_id, user_id, tags, trace_id) ON prism_gateway.usage_records TO prism_gateway_app;
```

| Property | How |
|---|---|
| A query issued without a tenant returns no rows | The setting is then null or empty, and no row has a null or empty tenant |
| The setting cannot leak between requests | It is set with `set_config('prism.tenant_id', $1, true)`: local to the transaction. It is the first statement of the batch that holds the statements it protects. This also holds behind a pooler in transaction mode |
| A scope across tenants reads, and does not write | Only the select policy admits a scope. An insert, an update or a delete always needs the tenant of the row, so the roll-up and the purge find their work in a scope and then do it tenant by tenant |
| A scope cannot be opened by accident | Two types set `prism.scope`, and an architecture test keeps the setting out of every other. The implementation of `IGatewayManagementReader` sets `management`; it takes a `GatewayManagementScope`, which only the authorisation service can make, after it has checked the permission and written the audit record. `GatewaySystemScope` sets `system`; it is internal to the store package, it names the background service that opens it, and no member of a public interface leads to it (GW-TEN-8) |
| A partition cannot be reached around the policy | The policies are on the partitioned table, and they apply to a query that goes through it. The application role is granted nothing on a partition itself, so it cannot name one |
| A new table cannot be forgotten | The baseline migration defines a function that creates the four policies for a table, and the script of every tenant-owned table calls it. A test fails when a table with a `tenant_id` column has fewer than four policies, or has row-level security that is not forced |
| The owner is bound too | Forced row-level security applies the policies to the owner. The purge command sets the tenant for each tenant it purges, like any writer |

The two settings, `prism.tenant_id` and `prism.scope`, are the pair that Prism-Agents proposes for the suite contract, so that the tables of every Prism component obey one pair. Each is local to a transaction, so two components in one process cannot see one another's value.

The session setting is made by the store's own code. The database layer therefore guards against a query that forgets its tenant, not against code that names the wrong tenant on purpose. The store interfaces guard against that: they have no member that could be asked for another tenant's row without naming that tenant.

## 6. Migrations and upgrades

| Aspect | Design |
|---|---|
| Form | Numbered SQL scripts, `V0001__baseline.sql` onward, embedded in `Prism.Gateway.Stores.PostgreSql` as a **migration set**. Plain SQL, so that an operator can read what will run |
| The tool | `prism-gateway migrate` applies the set. It connects as the owner role. A suite migrator, or the tool of Prism-Agents, applies every migration set it finds among the referenced packages, this one included, so a deployment of the suite runs one command (GW-STO-3) |
| One at a time | The migrator holds a PostgreSQL advisory lock for the schema while it works. Each script runs in a transaction of its own that also moves `schema_info`, so a script is applied whole or not at all |
| Version record | `schema_info` holds the schema's `major.minor` version and the number of the last script |
| Start-up check | A host process compares the version it needs with `schema_info` before it serves a call. It refuses to start against a database with no version, an older version, or another major version, and the error names the command to run. It accepts a newer minor version of its own major version (GW-STO-3) |
| Rolling upgrade | A minor release only adds: columns with defaults, tables, indexes. The previous minor release therefore still runs against the new schema. A release also writes only formats that the previous minor release can read: a new `format_version` of a `jsonb` value is read from one minor release and written from the next. Instances of two consecutive minor versions can therefore share a database (GW-STO-4). Removal happens in the next major version |
| Partitions | `migrate` creates the monthly partitions of `usage_records` for the next 24 months, and a default partition for anything beyond. It is safe to run again, and a deployment runs it at each upgrade. The store's health check reports degraded when fewer than two months remain ([07](07-hosting-observability-and-operations.md)) |
| PostgreSQL versions | Every major version in community support when a release ships. The schema requires no extension: partitioning, row-level security, `jsonb`, the `uuid` type and block-range indexes are in core PostgreSQL, and identifiers are made by the application (GW-STO-2) |
| Destructive scripts | `GatewayMigrator.FindDestructive` finds DROP, RENAME, a change of a column's type and TRUNCATE in a script. `RollingUpgradeTests` holds every script after a major version's baseline to it, so a destructive minor script fails the build rather than a deployment. A reader refuses a usage record whose `format_version` is newer than it can read |
| Verification | An upgrade test applies the migrations to a database of the previous release that holds records, counters and settings, and then runs the previous and the new release against it side by side |

The store connects with the data source that the host registers, or with `Prism:Gateway:Stores:PostgreSql:ConnectionString`. Every command has a timeout, `Prism:Gateway:Stores:PostgreSql:CommandTimeout`, 10 seconds by default.

## 7. The in-memory implementations

The core package ships an in-memory implementation of every interface of section 3 (GW-STO-1). `AddPrismGateway` registers them, so a gateway works with no service but a model provider. They are for development, for tests, and for an embedded host of one process that needs no durable accounts.

| Property | Detail |
|---|---|
| Same contract | They pass the same suites as the PostgreSQL stores, `TCK-GATEWAY-STORE` and `TCK-GATEWAY-TENANCY` |
| Same guards | An append is idempotent by record id and moves the counters with the records. A settings write checks the expected version. The warning mark is set once |
| Tenant first | Every structure is a dictionary by tenant, and no member can read without one |
| Sums | Computed from the records on each call. There is no roll-up |
| Bounded | At most `Prism:Gateway:Stores:InMemory:MaxRecordsPerTenant` records for a tenant, 100,000 by default. The oldest are evicted first. Their amounts stay in the counters, and leave the sums. The ids of evicted records go with them, so a process that runs for months holds a bounded set; an evicted record appended again is therefore taken again. Records are kept in time order as they arrive, so an append past the bound does not re-sort the list |
| Not durable | Nothing survives the process |
| Not shared | Each process has its own. Two instances with in-memory stores each apply a tenant's quota to their own calls, which the start-up log says in a warning when quotas are set |

With no store at all, `WithoutStores()`, none of these is registered (GW-STO-5). [04](04-usage-cost-and-quotas.md), section 12 says what then works.

## 8. Data lifecycle

**Retention (GW-USE-9).** The periods and who sets them are in [04](04-usage-cost-and-quotas.md), section 11. This is what the command `prism-gateway usage purge` does in the database, under the owner role.

| Step | How |
|---|---|
| The deployment's period for records | Given the owner role's connection (`usage purge --connection`, or `Prism:Gateway:Stores:PostgreSql:OwnerConnectionString`), it drops each monthly partition of `usage_records` that lies wholly before the period (`GatewayMigrator.DropExpiredPartitionsAsync`). Dropping a partition is one catalogue change, takes no time that grows with the rows, and leaves no dead rows behind |
| A tenant's shorter period | In the `system` scope it reads the tenants whose current settings set `RetentionDays`. For each, in that tenant's scope, it calls `IUsageLedger.PurgeAsync`, which deletes the tenant's rows of `usage_records` before the tenant's cut-off, in batches of 10,000 rows, each in its own transaction |
| The roll-up and the counters | The same call deletes the tenant's rows of `usage_daily` before the roll-up's period, and its rows of `quota_usage` for periods that ended before the records' cut-off |
| Safe to repeat | Each step removes what is past its cut-off and nothing else. A run that is interrupted is run again |

**Deleting a tenant (GW-TEN-6).** `IGatewayAdministration.DeleteTenantAsync` removes all that the gateway holds for a tenant ([06](06-tenancy-and-security.md), section 4).

| # | Step | Store member |
|---|---|---|
| 1 | Flush this process's recorder, so that the tenant's waiting records are in the ledger before it is emptied | `IUsageRecorder.FlushAsync` |
| 2 | Delete every version of the tenant's settings. The notification evicts the tenant's cached settings and clients in every process | `ITenantSettingsStore.DeleteAsync` |
| 3 | Remove the tenant's assigned limits | `IQuotaStore.SetLimitsAsync` with `TenantQuotas.None` |
| 4 | Delete the tenant's usage records in batches of 10,000 rows, then its roll-up rows and its counters | `IUsageLedger.DeleteTenantAsync` |

| Rule | Detail |
|---|---|
| Each step can run again | A deletion that is interrupted is called again and finishes. The result states how many rows of each kind were removed |
| Late records | A call of the tenant that ends on another instance while the deletion runs can leave a record behind. A host stops the tenant's calls before it deletes, and a second call of the deletion removes what arrived in between |
| What is not the gateway's to delete | The audit records, which are in the deployment's audit trail and have their own retention. The values of the tenant's secrets, which are in the host's secret store. Copies of records that a sink received. Telemetry that was exported |
| The accounts | Deleting a tenant deletes its accounts. An operator who needs them exports the tenant first |

**Exporting a tenant (GW-TEN-6).** `IGatewayAdministration.ExportTenantAsync` writes one archive to a stream.

| Aspect | Design |
|---|---|
| Form | A ZIP archive, written as a stream, with bounded memory. The server package's export route (and the `prism-gateway` tool) build the archive in memory before sending or saving it |
| `manifest.json` | The format name `prism-gateway-tenant-export` and its version, 1; the tenant; when the export began and ended; the version of the gateway and of the schema; and for each file its name, its number of rows and its SHA-256 |
| One file for each table | `tenant_settings.ndjson`, `quotas.ndjson`, `quota_usage.ndjson`, `usage_daily.ndjson` and `usage_records.ndjson`: newline-delimited JSON, one row a line, under the column names of section 4, oldest first |
| Values | A time is ISO 8601 in UTC. A cost or a counter is a decimal string, so that no reader rounds it. An unknown cost is `null` |
| Who writes what | The ledger writes the three files of the tables it owns, through `TenantExportWriter`. The administration service writes the settings and the quotas from the other two stores, and the manifest last |
| Not a snapshot | Records are read in pages. A record that is appended while the export runs may or may not be in it, and the manifest's two times say when that was |
| No secrets | Settings hold references to secrets, so the archive holds none. It does hold the tenant's endpoints and the tags of its calls, which is why the operation needs the permission `gateway.tenants.export` |

**Backup and restore.** All durable state of the gateway is in the schema `prism_gateway`, in the database that the other Prism products use. One point-in-time backup of that database is therefore a complete backup of every Prism component, and no second store has to be captured at the same instant (GW-STO-2). After a restore, the records and the counters agree, because an append writes both in one transaction. The roll-up of the newest days is rebuilt by its next run. The price table and the connections are configuration, and are restored with the deployment.

## 9. A time budget for the PostgreSQL stores

GW-NFR-PERF-4 leaves no room for the database in a call: the budgets below are for work behind the recorder's channel, and for the two reads that a call can wait for ([04](04-usage-cost-and-quotas.md), section 13). They hold on the reference deployment that the test plan defines ([10](10-test-strategy-and-conformance.md)).

| Operation | Round trips | Budget at the 95th percentile |
|---|---|---|
| A flush: the append of up to 100 records of one tenant, with its counters | 1 for each tenant in the batch | 15 ms for each tenant |
| A quota read, `GetUsageAsync` | 1 | 3 ms |
| A settings read, `GetAsync`, at most once in 30 seconds for a tenant in a process | 1 | 3 ms |
| A warning mark | 1 | 3 ms |
| A settings write, with its notification | 1 | 5 ms |
| A page of 100 records | 1 | 10 ms |
| A sum over 31 days from the roll-up | 1 | 20 ms |

| Tactic | Detail |
|---|---|
| One batch for each write | The tenant setting and the statements travel together. No write takes two round trips |
| Arrays, not rows | A batch of records is one insert over arrays, whatever its size |
| Prepared statements | Every statement is prepared on first use by the data source |
| Indexes lead with the tenant | A tenant's page, a tenant's counters and a tenant's settings are each a lookup by primary key |
| Locks are a tenant's own | An append locks the counter rows of its tenant for one statement. A tenant at its limits therefore does not slow another tenant's appends |
| Few connections | The flush holds at most `FlushConcurrency` connections, and the roll-up one. A call holds none, except for the moment of a quota or a settings read |
