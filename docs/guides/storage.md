# Storage

Requirements: section 7.9, `GW-STO-*`. Design 05.

The gateway stores three things:

- **Usage:** the ledger of usage records, and a daily roll-up.
- **Quotas:** limits, counters and warning marks.
- **Settings:** each tenant's settings, versioned.

It stores no content and no credential.

## Choosing a store

| Store | Register | Use |
|---|---|---|
| PostgreSQL | `.AddPostgreSqlStores(builder.Configuration)` | Every deployment. The default of every shipped host: the reference host, the `prism-gateway` tool and the integration tests |
| In memory | nothing: the default of the library | Development and tests. One process; nothing survives a restart. Quotas in memory are logged as a warning (event 4004) |
| None | `.WithoutStores()` | A host that wants only usage sinks: no ledger, no quotas, no stored settings |
| Your own | an adapter package; see [writing a store adapter](writing-a-store-adapter.md) | Another database |

## PostgreSQL

```csharp
builder.Services.AddPrismGateway(builder.Configuration)
    .AddOpenAI()
    .AddPostgreSqlStores(builder.Configuration);   // reads Prism:Gateway:Stores:PostgreSql
```

| Key | Default | Meaning |
|---|---|---|
| `ConnectionString` | — | The application role's login. Required unless the host registers an `NpgsqlDataSource` |
| `CommandTimeout` | 10 s | Every command |
| `AllowInsecureTransport` | false | Allows a connection without `SSL Mode=VerifyFull` |
| `RefuseBypassRls` | true | Refuse to start when the role is a superuser or has `BYPASSRLS` |
| `CheckSchemaAtStartup` | true | Refuse to start against a missing, older, or newer-major schema |
| `SumsFromRollup` | true | Read the sums of days that ended more than 24 hours ago from the daily roll-up |

### The schema

The schema `prism_gateway` sits beside other products' schemas in the same database. It needs no extension.

| Table | Holds |
|---|---|
| `usage_records` | One row per record, partitioned by month, with a default partition |
| `usage_daily` | The daily roll-up, made by a background service every `Usage:RollupInterval` (1 h) |
| `quotas`, `quota_usage` | Limits; counters per kind and period, and the warning mark |
| `tenant_settings` | Every version of every tenant's settings |
| `rollup_state` | One row: the span of days the roll-up covers |
| `schema_info`, `schema_history` | The schema's version, and each applied script with its checksum |

Every tenant-owned table:

- Has the tenant first in its key.
- Has row-level security enabled and forced, with four policies.

The stores set `prism.tenant_id` in each transaction, local to it. A query with no tenant set returns no rows, and a write is refused. Reads across tenants (`SumAllTenantsAsync`) use a management scope, `prism.scope`, that only the authorisation service can open.

### Roles

| Role | Can |
|---|---|
| `prism_gateway_owner` | Own the schema and run `prism-gateway migrate` |
| `prism_gateway_app` | Use the tables under row-level security. It cannot change the schema or rewrite an amount, a model, a time or an outcome of a record |

Grant each role to a login of your own. [Operations](../operations.md#preparing-and-upgrading-the-database) has the migration and upgrade procedure.

## Sums

Sums and reports read the daily roll-up for whole days that ended more than 24 hours ago and that the roll-up covers (`rollup_state`), and `usage_records` for the rest, while `Stores:PostgreSql:SumsFromRollup` is true (the default). If a record of those days arrived after the roll-up last ran, the sum reads `usage_records` alone, so a late record is never missed. A sum that filters or groups by a tag always reads `usage_records`. With `SumsFromRollup` false, every sum reads `usage_records`. A sum:

- Leaves out records with an unknown cost, and counts them.
- Is by any of the dimensions `tenant`, `day`, `kind`, `connection`, `model`, `feature`, `outcome`, `user`, `session`, `run`, `agent` and `resource`.
