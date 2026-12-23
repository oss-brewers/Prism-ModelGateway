# Phase 4 — Tenancy and storage

> **Revised 2026-12-23:** WP-4.2, a seventh table, `schema_history` ([STATUS.md](STATUS.md), section 4). Also: WP-4.3, sums read the roll-up only inside the span `rollup_state` covers, and the table `rollup_state`; WP-4.5, no retention service: `prism-gateway usage purge` does it, and with `--connection` drops partitions; WP-4.6, `GatewayMigrator.FindDestructive` and the `format_version` refusal.

**Goal.** The tenant as a concept of the library, with settings that only narrow what the deployment allows; durable storage on PostgreSQL in a schema of its own, isolated by tenant in the database as well as in code; and the life of what is stored: retention, forgetting, deletion, export and upgrade.

**Milestone.** M4 — Tenant-safe at rest.

**Effort.** 9.5 engineer-weeks in 6 work packages.

**Entry criteria.** Phase 3 is complete as far as work package 3.6: the store interfaces and their suite exist, and the quota path reads counters through them.

**Exit criteria.**

1. `TCK-GATEWAY-STORE` passes on PostgreSQL 15, 16, 17 and 18, and still passes in memory.
2. `TCK-GATEWAY-TENANCY` passes in memory and on PostgreSQL: with the application role, no query returns or changes another tenant's row, with or without a correct `WHERE` clause.
3. A request that names no tenant is refused, and no tenant setting can permit what the deployment forbids.
4. The application role cannot change the schema, and a host refuses to start against a schema version it does not support.
5. Two instances on one database share a tenant's quota, and recording usage stays within the budget of [design 05](../design/05-data-design.md), section 9.
6. After a tenant is deleted, no table of `prism_gateway` holds a row of it.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 4.1 | Tenants and their settings | L | 3.4 |
| 4.2 | The PostgreSQL schema, migrations and roles | L | 3.4 |
| 4.3 | The PostgreSQL stores | XL | 4.2 |
| 4.4 | The tenant isolation suite | M | 4.3, 4.1 |
| 4.5 | Retention, forgetting, deletion and export | M | 4.3 |
| 4.6 | Rolling upgrade | S | 4.3 |

---

### WP-4.1 — Tenants and their settings

**Requirements:** GW-TEN-1, GW-TEN-2, GW-TEN-7; design 06 §1, §2 · **Depends on:** WP-3.4 · **Size:** L

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway`), `src/Prism.Gateway` (`Prism.Gateway.Tenancy`)

| Type | Responsibility |
|---|---|
| The tenant rule | Every request, store operation, usage record and quota names one tenant. A request with an empty tenant is refused. `Prism:Gateway:Tenancy:Mode` `SingleTenant` gives the tenant `default`, and `ModelRequest.For` fills it, so that such a host needs no tenancy code (GW-TEN-1) |
| `TenantModelSettings`, `TenantConnection`, `ConnectionRateLimit` | A tenant's settings: connections with credential references, permitted connections and models, routes, defaults, rate limits, its own quota cap, content capture, retention |
| `SettingsNarrowing` | The rule of design 06 §2, field by field: an allow-list can only shorten, a limit can only fall, a period can only shorten, and the switch that widens (content capture) needs the deployment's switch as well. A write that would widen is refused with `GatewayConfigurationException` naming the field. A stored value that became wider than a lowered deployment value is clamped when read, and reported |
| `TenantSettingsValidator` | When settings are written: every connection has a registered provider and fits its schema; routes and defaults name only what the tenant is permitted; a tenant's endpoint is allowed only when `AllowTenantConnections` is true |
| `TenantSettingsCache` | The effective settings of a tenant, cached for `Prism:Gateway:Tenancy:SettingsCacheExpiry` and invalidated through `ITenantSettingsChanges`, so that a change applies to calls that start after it, with no restart (GW-TEN-7). A tenant with no stored settings has the deployment's |
| Wiring | Fills the seams of phase 1: the connection resolver, the route resolver, the policy check, the rate limits and the quota cap now read the tenant's settings. The settings version enters the client cache key |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `TenantRequiredTests` | Component | an empty or missing tenant is refused on every entry point: the three kinds, the catalogue, the stores, the management operations · a single-tenant host works with no tenant in its code · a tenant identifier is compared exactly, with no trimming or case folding |
| `TenantSettingsTests` | Component | each field takes effect where it is read: a permitted model, a route, a default, a rate limit, a quota cap, retention · a tenant with no settings has the deployment's · a write records who and when, as a new version |
| `SettingsNarrowingTests` | Unit | for each field: narrower is accepted, equal is accepted, wider is refused with the field named (property test over generated settings) · content capture needs both switches · a stored value wider than a lowered deployment value is clamped and reported |
| `TenantSettingsReloadTests` | Component | a change applies to the next request, with no restart · a call in flight keeps the settings it started with · a second instance sees the change within the cache expiry · the old clients of the tenant are evicted |

**Coverage:** core thresholds; mutation score at least 70% for the narrowing rule · **Verify:** `test-unit`, `test-component`, `mutation`

**Done when:** exit criterion 3 holds.

---

### WP-4.2 — The PostgreSQL schema, migrations and roles

**Requirements:** GW-STO-2, GW-STO-3; design 05 §4 to §6 · **Depends on:** WP-3.4 · **Size:** L

**Code** — `src/Prism.Gateway.Stores.PostgreSql` (`Prism.Gateway.Stores.PostgreSql`)

| Item | Responsibility |
|---|---|
| `Migrations/0001_*.sql` … | Embedded SQL scripts, numbered and immutable once released. The first set creates the schema `prism_gateway` and its seven tables: `usage_records` (partitioned by month, append-only), `usage_daily`, `quotas`, `quota_usage`, `tenant_settings`, `schema_info`, and `schema_history`, which keeps the checksum of each applied script so that a changed script stops the migrator. No extension is required (GW-STO-2) |
| Row-level security | Every table but `schema_info` has row-level security enabled and forced, with one policy for each command, under the transaction-local settings `prism.tenant_id` and `prism.scope`. The policies are in the same migration as the table |
| Roles | `prism_gateway_owner` owns the schema and migrates. `prism_gateway_app` has data privileges only, cannot change the schema and cannot bypass a policy (GW-STO-3) |
| `GatewayMigrator` | Applies pending scripts in order, each in a transaction, under an advisory lock, and records each in `schema_info` with its checksum. A changed script stops the run. It creates the monthly partitions of `usage_records` for the next 24 months and a default partition, and is safe to run again |
| `SchemaGuard` | At start-up: refuses a schema older than the code needs or newer than it understands, with an error that names `prism-gateway migrate`; refuses a connection whose role can bypass row-level security |
| `PostgreSqlStoreOptions` | `ConnectionString`, `CommandTimeout`, `AllowInsecureTransport`; validated at start-up. TLS to the database is required unless the option allows otherwise |

The migration set is an embedded resource of this package, so that the tool of work package 6.3, the tool of Prism-Agents or a suite migrator can apply it.

**Tests** — `tests/Prism.Gateway.IntegrationTests`

| Test class | Tier | Cases |
|---|---|---|
| `MigrationTests` | Integration | an empty database reaches the current version · running twice changes nothing · two migrators at once apply each script once · a changed script is detected · partitions for 24 months and a default exist · each supported PostgreSQL version |
| `SchemaGuardTests` | Integration | an old schema refuses start-up and names the command · a newer schema refuses · a matching schema starts · a role with `BYPASSRLS` is refused |
| `DatabaseRoleTests` | Integration | the application role cannot create, alter or drop · it cannot disable row-level security · it cannot read `schema_info` for writing |
| `PostgreSqlOnlyDeploymentTests` | Integration | the gateway with its durable stores runs on one PostgreSQL database and no other service · its schema sits beside another product's schema in the same database with no name in common · no extension is installed |

**Coverage:** adapter thresholds · **Verify:** `test-integration`

**Done when:** exit criterion 4 holds; a database is prepared from nothing by the migrator alone.

---

### WP-4.3 — The PostgreSQL stores

**Requirements:** GW-STO-1, GW-TEN-4, GW-NFR-SCL-1, GW-NFR-PERF-4; design 05 §3, §5, §9 · **Depends on:** WP-4.2 · **Size:** XL

**Code** — `src/Prism.Gateway.Stores.PostgreSql`

| Type | Responsibility |
|---|---|
| `TenantSession` | Opens a connection, begins a transaction and sets `prism.tenant_id` and `prism.scope` for that transaction. The only way a store reaches the database |
| `PostgreSqlUsageLedger` | `AppendAsync` in one transaction for a tenant: inserts the batch with `ON CONFLICT DO NOTHING` on the key, and adds the amounts of the rows that were inserted to the four counters of `quota_usage`. Queries by keyset, newest first. Sums from `usage_daily` where the grouping allows, inside the span that `rollup_state` says the roll-up covers and only when no record of those days was recorded after it last ran (`PostgreSqlStoreOptions.SumsFromRollup`, on by default); from the records otherwise |
| `PostgreSqlQuotaStore` | Limits in `quotas`; counters from `quota_usage`; `MarkWarnedAsync` as one conditional update |
| `PostgreSqlTenantSettingsStore` | Versions in `tenant_settings`; an update is an insert of the next version that fails on a stale expected version; changes are announced with `LISTEN` and `NOTIFY`, with the cache expiry as the fallback |
| `PostgreSqlGatewayManagementReader` | Sums across tenants under the management scope, on a session of its own |
| `UsageRollupService` | Every hour, on one instance at a time (an advisory lock): recomputes the rows of `usage_daily` for each tenant and day with new records, and moves the covered span in `rollup_state` (an eighth table) forward |
| `AddPostgreSqlStores` | The builder method; replaces the in-memory stores |
| SQL | Hand-written, with parameters, no object-relational mapper. `WHERE tenant_id = …` is always written, with row-level security as the second layer (GW-TEN-4) |

This part is rewritten, not moved: Prism-RAG's persistence uses an object-relational mapper over other tables (design 08 §3).

**Tests** — `tests/Prism.Gateway.IntegrationTests`, `tests/Prism.Gateway.Benchmarks`

| Test class | Tier | Cases |
|---|---|---|
| `TCK-GATEWAY-STORE` on PostgreSQL | Conformance | the whole suite, on each supported server version |
| `RowLevelSecurityTests` | Integration | every table but `schema_info` has row-level security forced and four policies · with no session setting a query returns nothing and an insert fails · the setting does not outlive its transaction on a pooled connection |
| `TwoInstanceTests` | Integration | two instances on one database: a tenant's quota is refused on one after it was used up on the other, within the staleness bound · a settings change on one reaches the other · the roll-up runs on one at a time · neither needs the other for a correct answer (GW-NFR-SCL-1) |
| `StoreTimeBudgetTests` | Perf | the round trips and the time of an append, a counter read and a settings read, against design 05 §9 |
| `UsageRecordingBenchmark` | Perf | what recording usage adds to a call at the 95th percentile on the reference deployment, against 1 ms (GW-NFR-PERF-4) |

**Coverage:** adapter thresholds · **Verify:** `test-integration`, `test-conformance -Integration`, `bench`

**Done when:** exit criteria 1 and 5 hold; no store method reaches the database but through `TenantSession`.

---

### WP-4.4 — The tenant isolation suite

**Requirements:** GW-TEN-5; design 06 §3; design 10 §7.5 · **Depends on:** WP-4.3, WP-4.1 · **Size:** M

**Code** — `src/Prism.Gateway.Conformance` (`Prism.Gateway.Conformance.Tenancy`)

| Type | Responsibility |
|---|---|
| `TenancyConformance` (`TCK-GATEWAY-TENANCY`) | The suite of design 10 §7.5: through the interfaces, with tenant A's argument and tenant B's identifiers, guessed identifiers included; through raw SQL under the application role for a database adapter; the schema's shape; the roles; the one cross-tenant path |
| `TwoTenantSeed` | Two tenants with data of the same shape in every store |
| `SchemaInspector` | Reads the catalogue of a PostgreSQL schema: which tables have a tenant first in their key, forced row-level security and four policies |
| The layer report | For each of the six layers of design 06 §3, the test that proves it; generated into the documentation |

**Tests** — `tests/Prism.Gateway.Conformance.Tests`, `tests/Prism.Gateway.SecurityTests`

| Test class | Tier | Cases |
|---|---|---|
| `TCK-GATEWAY-TENANCY` in memory and on PostgreSQL | Conformance, Security | every case of design 10 §7.5 · the answer for another tenant's identifier does not differ from that for one that does not exist |
| `ConformanceKitSelfTests` | Conformance | the suite fails a store that ignores the tenant argument · a schema with a table that lacks its policies · a role that can bypass row-level security (adds to WP-2.1) |
| `TenantClientIsolationTests` | Security | the process layer, on the full stack: clients, cache entries, buckets and counters of two tenants never meet (adds to WP-1.4) |

**Coverage:** n/a for the suite · **Verify:** `test-conformance -Integration`, `test-security`

**Done when:** exit criterion 2 holds; the suite is part of the conformance suite of every store adapter.

---

### WP-4.5 — Retention, forgetting, deletion and export

**Requirements:** GW-USE-9, GW-TEN-6; design 04 §11; design 05 §8; design 06 §4 · **Depends on:** WP-4.3 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Lifecycle`), `src/Prism.Gateway.Stores.PostgreSql`

| Type | Responsibility |
|---|---|
| Retention, by `prism-gateway usage purge` | No service runs it by itself: the operator's scheduler runs the command (design 04 §11, design 05 §8). Given the owner's connection (`--connection`), it first drops the monthly partitions wholly past the deployment's period (`GatewayMigrator.DropExpiredPartitionsAsync`); then it purges tenant by tenant. It purges records older than `Prism:Gateway:Usage:RetentionMonths`, or a tenant's shorter `RetentionDays`, and daily rows older than `DailyRetentionMonths`. On PostgreSQL a whole month that is past retention for every tenant is dropped as a partition; otherwise rows are deleted in batches. One instance at a time |
| Forgetting | `IUsageLedger.RemoveTagsAsync(tenant, UsageTagFilter)` clears the user, session and run tags of matching records. Counts, costs and sums are unchanged. Prism-Agents calls it when a session, a run or a user's data is deleted |
| `TenantDeletion` | `DeleteTenantAsync` on each store: records, daily rows, counters, limits and every version of the settings. The cached clients, buckets and settings of the tenant are dropped in the process. Returns what was removed |
| `TenantExportWriter`, `ExportTenantAsync` | One file for each table, in a documented format, into a stream that the caller supplies |

**Tests** — `tests/Prism.Gateway.IntegrationTests`, `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `UsageRetentionTests` | Integration | records past retention are removed and those within it are kept · a tenant's shorter period applies · a tenant cannot lengthen the deployment's · a whole month is dropped as a partition · the purge can be interrupted and resumed · daily rows follow their own period |
| `TenantDeletionTests` | Integration | after deletion no table of `prism_gateway` holds a row of the tenant · the report matches what was removed · another tenant's data is untouched · the tenant's cached clients are gone · a call made after deletion starts with nothing |
| `TenantExportTests` | Integration | the export holds every table's rows for the tenant · it holds nothing of another tenant · it holds no credential, only references · it can be read back by the documented format |

**Coverage:** core and adapter thresholds · **Verify:** `test-integration`, `test-component`

**Done when:** exit criterion 6 holds. The management entries, their permissions and their audit records arrive with work package 5.3.

---

### WP-4.6 — Rolling upgrade

**Requirements:** GW-STO-4; design 05 §6; design 07 §10 · **Depends on:** WP-4.3 · **Size:** S

**Code** — `tests/Prism.Gateway.IntegrationTests`, the pipeline

| Item | Responsibility |
|---|---|
| The expand-and-contract rule | A migration of a minor release only adds. A removal comes one minor release after the code stopped using what is removed. `GatewayMigrator.FindDestructive` finds DROP, RENAME, a change of a column's type and TRUNCATE, and `RollingUpgradeTests` holds every script after a major version's baseline to it, so a destructive script fails the build rather than a deployment |
| The format version | Usage records and stored settings carry a format version; a reader ignores fields it does not know and refuses a version it cannot read. A usage record whose `format_version` is newer than the reader's is refused |
| The upgrade harness | Runs the previous released build and the candidate against one database. Before the first release, "previous" is a frozen build from the end of this phase with a deliberately older format |

**Tests** — `tests/Prism.Gateway.IntegrationTests`

| Test class | Tier | Cases |
|---|---|---|
| `RollingUpgradeTests` | Integration | the old and the new build append to one ledger and read each other's records · the old build runs on the migrated schema · a settings version written by the new build is read by the old, less the fields it does not know · the migration check rejects a destructive script |

**Coverage:** n/a · **Verify:** `test-integration`

**Done when:** instances of two consecutive minor versions can run against one database for the length of an upgrade.
