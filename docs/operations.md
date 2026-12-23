# Operations

This guide is for whoever deploys and runs the gateway. It covers:

- Deployment shapes.
- Preparing and upgrading the database.
- Rotating a credential.
- Changing prices.
- Reading usage.
- Quotas and their warnings.
- Health statuses.
- Running several instances.

## Deployment shapes

| Shape | What runs | Store | When |
|---|---|---|---|
| **Embedded** | A product (Prism-Agents, Prism-RAG, Prism AI Workflow) calls `AddPrismGateway()` in its own process | PostgreSQL, through `.AddPostgreSqlStores()` | The usual shape: no extra hop, and the product's own authentication |
| **Shared service** | `Prism.Gateway.Host`, the reference host, serves the OpenAI-shaped routes to several products or tools | PostgreSQL | One place for credentials and quotas across products, or a client that only speaks OpenAI's protocol |
| **Development** | Embedded, with no store | In memory, one process | A laptop, tests, samples. Nothing survives a restart, and quotas hold for one process only |

Several products, or several instances of one product, can share one database. Quotas and usage are then shared too: a tenant's quota is one quota however many processes serve it.

### The reference host

The reference host is `src/Prism.Gateway.Host`, with a `Dockerfile` that runs as a non-root user. Build the image from the `Prism-Gateway` folder, whose `.dockerignore` keeps the build context to the sources:

```powershell
./build.ps1 image      # docker build -f src/Prism.Gateway.Host/Dockerfile -t prism-gateway:dev .
```

The image:

- **Runs as a non-root user.** It is the base image's `app` user (uid 1654), and that user cannot write to `/app`.
- **Contains no secret.** The connection string's password, the providers' keys and the identity provider's settings come from environment variables or mounted configuration when the container starts.
- **Listens on port 8080.** `/health/ready` follows the store check, and `/health/live` does not.
- **Needs no outbound access** beyond the providers you configure and the database. It sends no telemetry of its own and checks for no updates. Bearer tokens can be validated against the identity provider's published keys, which means reaching the identity provider. They can also be validated against a configured key (`Authentication:Schemes:Bearer:SigningKeys`), which needs no network at all.

The PostgreSQL schema is not created by the host. Run `prism-gateway migrate` under the owner role first, as described under [preparing the database](#preparing-and-upgrading-the-database). An endpoint that speaks OpenAI's protocol is a connection with `Provider` set to `openai-compatible` and an `Endpoint`.

| Setting | Meaning |
|---|---|
| `Authentication:Schemes:Bearer:Authority`, `...:ValidAudiences` | The JWT issuer and audience. Every route needs an authenticated caller |
| `Prism:Gateway:Host:TenantClaim` | The claim that holds the caller's tenant (default `prism_tenant`). A tenant named in a header or in the body is ignored |
| `Prism:Gateway:Host:MapManagement` | Maps the management routes under `/manage`. Off by default |
| `Prism:Gateway:Host:ManagementHost` | Answers management routes on this host name only. Use it to keep them off the public listener |
| `Prism:Gateway:Stores:PostgreSql:ConnectionString` | The application role's connection string. It requires `SSL Mode=VerifyFull` unless `AllowInsecureTransport` is true |

Management permissions come from the caller's `prism_permission` claims (`PermissionClaimsAuthorizer`), one claim for each permission. The routes are `/health/live` and `/health/ready`.

## Preparing and upgrading the database

The schema is `prism_gateway`. Two roles use it:

| Role | Can |
|---|---|
| `prism_gateway_owner` | Own the schema; run migrations |
| `prism_gateway_app` | Read and write rows under row-level security. It cannot change the schema, rewrite a usage record or bypass a policy |

Create a login for each role, then:

```powershell
prism-gateway migrate --dry-run --connection "<owner connection string>"   # lists the scripts it would apply
prism-gateway migrate --connection "<owner connection string>"
```

Without `--connection`, the tool reads `Prism:Gateway:Stores:PostgreSql:OwnerConnectionString`. The migration has these properties:

- **Idempotent:** a second run changes nothing.
- **Safe to run twice at once:** each script is applied once.
- **Recorded:** each script is recorded in `prism_gateway.schema_history` with its checksum.
- **Checked:** a changed script that has already been applied stops the run.

At start-up, the gateway refuses to run when:

- The schema is missing, older than the release expects, or of a newer major version. The message names the command to run.
- The application role is a superuser or has `BYPASSRLS` (`RefuseBypassRls`, on by default).

**Upgrade order:**

1. Run `migrate` with the new release's tool. A minor migration only adds, so the running instances keep working.
2. Roll the instances onto the new release.

A major migration says so in the release notes, and needs the instances stopped.

## Rotating a credential

A connection's `Credential` names a secret; the value lives in the secret provider. The default secret provider reads configuration:

- `Prism:Gateway:Secrets:<name>` for the deployment.
- `Prism:Gateway:Secrets:Tenants:<tenant>:<name>` for a tenant's own credential.

To rotate:

1. Put the new value in the secret store, under the same name.
2. Wait. A credential is kept for at most `Secrets:MaxAge` (5 min by default). A new client is then built with the new value, and the old client is dropped.
3. Revoke the old key at the provider once `MaxAge` has passed.

When the provider refuses a credential (`model.auth_failed`), the cached client is dropped at once, so the next call reads the secret again. Use `prism-gateway connections check <name> [--tenant <id>]` to confirm the new key works. It makes the cheapest authenticated request, with no prompt, and does not retry.

## Changing prices

Prices are the operator's configuration, under `Prism:Gateway:Prices:<connection>/<model>`, per million tokens in `Prism:Gateway:Currency`. Tenants and management operations cannot change them. A change of configuration is read without a restart:

- **A valid table** takes effect for calls that start afterwards. It is audited (`prices.change`) and logged (event 2006).
- **An invalid table** is rejected whole, and the previous table stays in force (event 2007).

Every usage record carries the price version it was costed with. A model with no price has an unknown cost: it is not recorded as zero, and a tenant with a cost quota is refused that model (`model.not_permitted`).

## Reading usage

```powershell
prism-gateway usage report --from 2026-12-01 --to 2027-01-01 --tenant acme --by model --format table
prism-gateway usage report --from 2026-12-01 --to 2027-01-01 --by tenant --format csv   # across tenants
```

- `--to` is exclusive.
- Without `--tenant`, the tool reads across tenants, which needs `gateway.usage.read_all_tenants` and is audited.
- `--format` takes `table`, `csv` or `json`.
- Sums leave out calls with an unknown cost, and report how many there were.

Over HTTP, the same reads are `GET /manage/tenants/{tenant}/usage`, `/manage/tenants/{tenant}/usage/sums` and `/manage/usage/sums`.

Retention:

- Records are kept for `Usage:RetentionMonths` (13).
- The daily roll-up is kept for `Usage:DailyRetentionMonths` (36).
- A tenant can shorten its own retention down to `Usage:MinRetentionDays` (35).

`prism-gateway usage purge` removes what is past retention. Nothing runs it by itself, so schedule it, for example daily. Given the owner role's connection (`--connection`, or `Prism:Gateway:Stores:PostgreSql:OwnerConnectionString`), it first drops the monthly partitions of `usage_records` that lie wholly past the deployment's period, which takes no time that grows with the rows. Then it purges tenant by tenant, for tenants with a shorter retention and for the roll-up and counters. It is safe to run twice.

## Quotas and warnings

A tenant's limits are the lower of:

- The deployment's defaults (`Prism:Gateway:Quotas:Defaults`).
- The limits set through management (`PUT /manage/tenants/{tenant}/quotas`, or `IGatewayAdministration.UpdateQuotasAsync`).
- The tenant's own cap in its settings.

The periods are a UTC day and a UTC month.

- **The warning.** At `WarningShare` (0.8) of a limit, one warning is raised per limit and period, as log event 3001 and the counter `prism.gateway.quota.warnings`. Alert on it.
- **The refusal.** At the limit, calls are refused with `quota.exceeded` (HTTP 429 with `Retry-After` until the period ends).
- **Overshoot.** Counters may be up to `MaxStaleness` (5 s) old. A tenant can therefore overshoot by the calls that start in that window, plus the calls already in flight.
- **An unreadable store.** If the counters cannot be read in `ReadTimeout` (2 s) and the cached entry is older than `MaxStaleness`, calls are refused with `gateway.unavailable` rather than let through.

## Health statuses

`/health/ready` runs `AddPrismGatewayStore()`. `AddPrismGatewayConnection(name, tenant)` adds a check of one connection, cached for 60 s.

| Check | Status | Description | What to do |
|---|---|---|---|
| Store | Healthy | `store.ok` | — |
| Store | Degraded | `ledger.retrying` | Appends are failing and being retried. Calls still work. Look at the database |
| Store | Degraded | `usage.dropped` | Records were dropped because the recorder's channel was full or appends kept failing. Usage is under-reported. Look at `prism.gateway.usage.dropped` and the database |
| Store | Degraded | the store's own description | The store answered slowly or partly |
| Store | Unhealthy | `store.unreachable`, or the store's description | The database cannot be reached in 5 s. Calls that need a settings or quota read will be refused (`gateway.unavailable`) |
| Connection | Healthy | `connection.ok` | — |
| Connection | Degraded | `connection.slow` | The check took longer than 5 s |
| Connection | Unhealthy | an error code, such as `model.auth_failed` | See [error codes](reference/error-codes.md). `model.auth_failed` usually means a rotated or revoked key |

`/health/live` only says the process answers. Do not restart on a failed readiness check: the store being down is not cured by a restart.

## Several instances

Different things are shared between instances, or kept per process:

- **Shared through the database:** usage, quota counters and tenant settings. A settings change on one instance reaches the others within `Tenancy:SettingsCacheExpiry` (30 s).
- **Per process:** rate limits (`RateLimits:Connections:<connection>`). With N instances, a tenant can reach N times the configured rate.

Set the per-process limit to the provider's limit divided by the number of instances. Alternatively, rely on the provider's own throttling: `model.rate_limited` is retried with the provider's `Retry-After`.

The client cache is also per process, so a credential rotation reaches each instance within `Secrets:MaxAge`.

## Timeouts and what fails closed

[Inventories](reference/inventories.md) lists every network call with its default timeout, and every check that refuses a call when it cannot be evaluated. The defaults are:

| Timeout | Default |
|---|---|
| An attempt | 120 s |
| All attempts on one model | 180 s |
| A connect | 10 s |
| A store command | 10 s |
| Each check | 2 s |
| A secret read | 5 s |
