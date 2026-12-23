# Tenancy

Requirements: section 7.7, `GW-TEN-*`. Design 06 §1–§4.

The gateway is multi-tenant by design. Every call, connection, usage record, quota and setting belongs to one tenant, and every request says which. Nothing is ambient: there is no current tenant in a static or an async-local that a request could inherit by accident.

## Modes

| Mode | Set by | Meaning |
|---|---|---|
| Multi-tenant | the default | Every request names its tenant |
| Single-tenant | `o => o.Tenancy.SingleTenant()` | One tenant, `default`, which `ModelRequest.For(...)` uses. The rest works the same way |

A tenant identifier has letters, digits, `-`, `_` and `.`, and at most 128 characters. It is compared exactly. An identifier that starts with `$` is reserved for the gateway.

## A tenant's settings

A tenant's settings (`TenantModelSettings`) narrow what the deployment allows, and never widen it:

| Setting | Meaning |
|---|---|
| `Connections` | The tenant's own connections, or overlays that give a deployment's connection the tenant's credential |
| `PermittedConnections`, `PermittedModels` | Allow-lists. `connection/*` permits a connection's every model. Null: everything the deployment permits |
| `Routes`, `Defaults` | The tenant's own, within its permitted models |
| `RateLimits` | Lower limits per connection |
| `Quotas` | The tenant's own cap |
| `CaptureContent` | The tenant's consent to content in telemetry. It takes effect only with the deployment's switch too |
| `RetentionDays` | Shorter retention of its usage records, within the deployment's bounds |

Writing and reading settings:

- **Writes.** Settings are written through `IGatewayAdministration.UpdateSettingsAsync(caller, tenant, settings, expectedVersion, ct)`, or `PUT /manage/tenants/{tenant}/settings` with `If-Match`.
- **Versions.** Every write makes a new version. A write that names a stale version is refused with `settings.version_conflict` (HTTP 412). One without a version gets HTTP 428.
- **Narrowing.** A write that would widen what the deployment allows is refused with `settings.exceeds_deployment`. The rule is applied again on every read, so a later narrowing of the deployment clamps settings already stored. Clamping is logged (event 4001).
- **Caching.** Settings are cached for `Tenancy:SettingsCacheExpiry` (30 s). On PostgreSQL, a change on one instance reaches the others within that time.
- **Failure.** When settings cannot be read in 2 s and the cached entry has expired, calls for that tenant are refused with `gateway.unavailable`.

## What keeps tenants apart

Six layers, each proved by its own tests. See [layers of isolation](../reference/isolation-layers.md).

1. **The request:** no tenant, no client.
2. **The process:** provider clients, rate-limit buckets, quota counters and cache entries are keyed by the tenant first. Only the client cache calls a provider's factory.
3. **Store interfaces:** every operation takes the tenant as its first argument. Only `IGatewayManagementReader` reads across tenants, and it needs a `GatewayManagementScope`, which only the authorisation service can make.
4. **The database session:** each transaction sets `prism.tenant_id`, local to that transaction.
5. **Row-level security:** four policies, forced, on every tenant-owned table.
6. **Database roles:** the application role cannot bypass a policy or change the schema.

A thing of another tenant is **unknown**, not forbidden. The answer for another tenant's identifier is the same as for one that does not exist, so identifiers cannot be probed.

## A tenant's life

| Operation | How | Permission |
|---|---|---|
| Start | Nothing to do. A tenant exists once a request names it; it gets the deployment's defaults | — |
| Export | `ExportTenantAsync`, `prism-gateway tenants export <id> --out <folder>`, `POST /manage/tenants/{tenant}/export`. A ZIP with `manifest.json` and one newline-delimited JSON file per table: `usage_records`, `usage_daily`, `quotas`, `quota_usage`, `tenant_settings` | `gateway.tenants.export` |
| Delete | `DeleteTenantAsync`, `prism-gateway tenants delete <id>`, `DELETE /manage/tenants/{tenant}`. Removes every row of the tenant from every table, its cached settings and its rate-limit buckets | `gateway.tenants.delete` |

Both are audited.
