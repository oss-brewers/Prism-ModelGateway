# Phase 5 — Security and management

> **Revised 2026-12-23:** WP-5.5, the timeouts are stated once in `TimeoutInventory`, which the call sites read and `TimeoutCoverageTests` holds ([STATUS.md](STATUS.md), section 4).

**Goal.** The controls around a call and around the gateway's own administration: credentials that are seen nowhere, a guard on endpoints that a tenant supplies, redaction and the two consents for content, authorised and audited management operations, and the rule that a check which cannot be evaluated refuses.

**Milestone.** M5 — Governed.

**Effort.** 5.5 engineer-weeks in 5 work packages.

**Entry criteria.** Work packages 1.4, 3.5, 4.1 and 4.5 are complete.

**Exit criteria.**

1. A known credential, used in calls, checks and failures, is found in no log record, span, metric, usage record, audit record, exception message or health report.
2. A tenant's own endpoint is refused unless the host's guard allows it, and the address that is connected to is the address that was checked.
3. A marker placed in a prompt and in a response appears in no span, metric or log unless the operator and the tenant both turned capture on.
4. Every management operation refuses a caller without its permission, and every operation and every refusal is in the audit trail.
5. For every check that guards a tenant, a policy or a quota, there is a test in which it throws and one in which it times out, and in both the call or the operation is refused.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 5.1 | Secrets and the endpoint guard | M | 1.4, 4.1 |
| 5.2 | Redaction and content capture | M | 1.5, 4.1 |
| 5.3 | Management operations and authorisation | L | 3.5, 4.5, 2.6 |
| 5.4 | Audit | S | 5.3 |
| 5.5 | Failing closed, and what leaves the deployment | M | 5.1, 5.3 |

---

### WP-5.1 — Secrets and the endpoint guard

**Requirements:** GW-SEC-1, GW-SEC-3; design 06 §6, §7 · **Depends on:** WP-1.4, WP-4.1 · **Size:** M

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Hosting`), `src/Prism.Gateway` (`Prism.Gateway.Security`, `Prism.Gateway.Net`)

| Type | Responsibility |
|---|---|
| Secret handling, completed | A credential comes from `ISecretProvider` and is revealed only where a request is signed. Settings, records, exceptions and health reports hold a `SecretReference`, never a value. A tenant's secret is asked for with the tenant, and the default provider reads it under `Prism:Gateway:Secrets:Tenants:<tenant>:` (GW-SEC-1) |
| `IEndpointGuard`, `EndpointVerdict` | The host interface of design 06 §7. The default refuses every endpoint that came from a tenant's settings. `UseEndpointGuard<T>` registers the host's. Prism-Agents registers its outbound guard behind it |
| Guarded transport | The seam of WP-1.4: the handler of an endpoint that came from a tenant's settings calls the guard when the settings are written, when a client is built, and for each address it connects to, so that a name which resolves differently later is still checked. The operator's own endpoints are trusted and are not guarded |
| `EndpointBlockedException` | Code `endpoint.blocked`. Its message names the connection and the reason, and no address inside a tenant's network. The refusal is audited (WP-5.4) |

**Tests** — `tests/Prism.Gateway.SecurityTests`, `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `SecretCaptureTests` | Security | a known credential, used by a successful call, a failed call, a connection check and a refused credential, is searched for in every log record, span, metric, usage record, audit record, exception message and health report of the run: no occurrence · a `SecretValue` prints and serialises as a mask · settings hold references only |
| `EndpointGuardTests` | Security | a tenant's endpoint with no guard registered is refused · one the guard refuses is refused when the settings are written and when a client is built · the address connected to is the address checked, with a name that resolves differently the second time · a redirect to a refused address is refused · the operator's endpoint is not guarded · the refusal is audited and reveals no internal address |

**Coverage:** core thresholds · **Verify:** `test-security`, `test-component`

**Done when:** exit criteria 1 and 2 hold.

---

### WP-5.2 — Redaction and content capture

**Requirements:** GW-SEC-5, GW-SEC-6; design 06 §9; design 02 §1 · **Depends on:** WP-1.5, WP-4.1 · **Size:** M

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Hosting`), `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `IRedactor`, `RedactionContext`, `RedactionPurpose` | The host interface: redacts text for the purpose `ModelCall` or `Telemetry`. None is registered by default. `UseRedactor<T>` registers one |
| `RedactionChatClient` | Replaces the placeholder of WP-1.5, as decorator 5. Rewrites outbound text content through the redactor for `ModelCall`, on a copy of the messages, when `Prism:Gateway:Redaction:Outbound` is on. It sits beneath retry and above telemetry, so that content which is captured is content that was redacted |
| Content capture | Prompt and response content reaches a span only when `Prism:Gateway:Telemetry:CaptureContent` is true and the tenant's `CaptureContent` is true. The choice is part of the client cache key. Captured content passes the redactor for `Telemetry` first, whenever a redactor is registered (GW-SEC-5) |
| A failing redactor | A redactor that throws or times out refuses the call. Unredacted text is never sent or exported in its place |

Extraction: starts from Prism-RAG's `RedactionChatClient`.

**Tests** — `tests/Prism.Gateway.Tests`, `tests/Prism.Gateway.SecurityTests`

| Test class | Tier | Cases |
|---|---|---|
| `RedactionTests` | Component | outbound text is rewritten before the provider sees it · the caller's own messages are not changed · tool arguments and non-text parts are left as the design says · with no redactor the decorator is absent · a redactor that throws refuses the call · a retry sends the redacted form again |
| `ContentCaptureTests` | Security | a marker in a prompt and in a response is in no span, metric or log with capture off · with the operator's switch alone, still none · with the tenant's switch alone, still none · with both, on spans only, after the telemetry redaction · one tenant's consent does not open another's content |

**Coverage:** core thresholds · **Verify:** `test-component`, `test-security`, `test-parity`

**Done when:** exit criterion 3 holds.

---

### WP-5.3 — Management operations and authorisation

**Requirements:** GW-SEC-7, GW-TEN-8; design 06 §4, §5 · **Depends on:** WP-3.5, WP-4.5, WP-2.6 · **Size:** L

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Management`, `Prism.Gateway.Hosting`), `src/Prism.Gateway` (`Prism.Gateway.Management`)

| Type | Responsibility |
|---|---|
| `IGatewayAuthorizer`, `GatewayResource` | The host's decision: may this caller do this, for this tenant, on this resource. The default grants nothing. `UseAuthorizer<T>` registers the host's |
| `GatewayPermissions` | The seven permissions as constants: `gateway.settings.read`, `gateway.settings.write`, `gateway.usage.read`, `gateway.usage.read_all_tenants`, `gateway.connections.check`, `gateway.tenants.delete`, `gateway.tenants.export` |
| `IGatewayAdministration`, `GatewayAdministration` | `GetSettingsAsync`, `UpdateSettingsAsync` (with the expected version, through the validator and the narrowing rule of WP-4.1), `GetQuotasAsync`, `UpdateQuotasAsync`, `CheckConnectionAsync`, `DeleteTenantAsync`, `ExportTenantAsync`. Every member takes the caller and is authorised before it acts |
| `IUsageReader`, completed | The permission checks of WP-3.5's seam. `SumAllTenantsAsync` needs `gateway.usage.read_all_tenants`, runs through `IGatewayManagementReader`, and is audited (GW-TEN-8) |
| `AuthorizationGate` | One place that calls the authoriser, throws `GatewayForbiddenException` on a refusal, and writes the refusal to the audit sink. A refusal does not say whether the tenant or the resource exists |
| What is not here | `IModelGateway` and `IModelCatalogue` take no caller: they are for a product's own code, which the host has already authenticated |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `AuthorizationMatrixTests` | Component | for each management operation and each permission: allowed with it, refused without it · the matrix is a committed table that the test reads, and an operation with no row fails · with the default authoriser everything is refused · a refusal reveals nothing about the resource |
| `CrossTenantOperationTests` | Component | reading the usage of all tenants needs its own permission · it is the only operation that returns more than one tenant's data · it is audited · a caller with a tenant's permission cannot widen a query to another tenant |
| `GatewayAdministrationTests` | Component | settings are read and updated with their version · a stale version is refused · a widening update is refused with the field named · quotas are read and updated · a connection check runs as the tenant · deletion and export return what the stores report |

**Coverage:** core thresholds · **Verify:** `test-component`

**Done when:** exit criterion 4 holds for authorisation; nothing is allowed when no authoriser is registered.

---

### WP-5.4 — Audit

**Requirements:** GW-SEC-8; design 06 §10 · **Depends on:** WP-5.3 · **Size:** S

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Hosting`), `src/Prism.Gateway` (`Prism.Gateway.Audit`)

| Type | Responsibility |
|---|---|
| `IGatewayAuditSink`, `GatewayAuditRecord` | The interface through which the gateway writes to the deployment's audit trail. It keeps no audit store of its own. The default writes a log record. Prism-Agents registers its audit store |
| `GatewayAuditWriter` | Writes one record for each action of design 06 §10: `settings.change`, `quota.change`, `prices.change`, `connection.check`, `tenant.delete`, `tenant.export`, `usage.read_all_tenants`, `authorization.refused`, `endpoint.blocked`. Each with actor, target, outcome, trace and the details the design lists. No credential and no content |
| Failure rule | A management operation whose audit write fails does not take effect: the write is awaited before the change is committed. A model call never waits for the audit sink |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `AuditCoverageTests` | Component | each action writes one record with its fields · the list of actions is a committed table that the test reads · a refused authorisation is audited with the permission · a change of prices is audited under `$system` with the old and the new version · a failing sink stops a management change and fails no model call · no record holds a credential or content |

**Coverage:** core thresholds · **Verify:** `test-component`

**Done when:** exit criterion 4 holds in full.

---

### WP-5.5 — Failing closed, and what leaves the deployment

**Requirements:** GW-SEC-9, GW-SEC-10, GW-NFR-REL-2; design 06 §11, §12; design 07 §11 · **Depends on:** WP-5.1, WP-5.3 · **Size:** M

**Code** — `src/Prism.Gateway`, `tests/Prism.Gateway.SecurityTests`

| Item | Responsibility |
|---|---|
| The fail-closed inventory | Every check in the gateway, as a committed table: the tenant's settings, the connection source, the policy, the capability check, the quota read, the endpoint guard, the redactor, the authoriser, the audit write of a management change. Each maps a thrown exception and a timeout to a refusal: `GatewayUnavailableException` for a call, a failed operation for management |
| Timeouts on checks | Each check has a timeout of its own: settings and the connection source 2 s, the quota read 2 s, a secret 5 s, the guard 2 s, the redactor 2 s, the authoriser 2 s |
| `TimeoutInventory` | Public, in `Prism.Gateway.Diagnostics`: states every bound once, and the call sites read it rather than a literal of their own. `TimeoutCoverageTests` holds each default equal to its option's, every I/O interface of the abstractions to a row, and the source free of literal timeouts. Every network call the gateway makes, with its default timeout: an attempt, all attempts, a connect, a connection check, a store command, a counter read, a secret read (GW-NFR-REL-2) |
| The egress inventory | The gateway connects to the providers that the operator and the tenant configured, to its store, and to nothing else. It has no telemetry of its own, no update check and no call to its authors (GW-SEC-10) |

**Tests** — `tests/Prism.Gateway.SecurityTests`, `tests/Prism.Gateway.ArchitectureTests`

| Test class | Tier | Cases |
|---|---|---|
| `FailClosedTests` | Security | for every row of the inventory: the check throws, and the call or the operation is refused; the check times out, and it is refused · a row with either test missing fails the build · no refusal is recorded as a provider's failure |
| `TimeoutCoverageTests` | Unit | by reflection and analysis, every call that performs I/O is reached through a path that has a timeout · each default of the inventory is the default of its option |
| `EgressInventoryTests` | Security | in a run that exercises every feature against scripted endpoints, the hosts connected to are exactly the configured providers and the store · with the network closed to everything else, every feature still works |

**Coverage:** core thresholds · **Verify:** `test-security`, `architecture`

**Done when:** exit criterion 5 holds; the two inventories are generated into the documentation.
