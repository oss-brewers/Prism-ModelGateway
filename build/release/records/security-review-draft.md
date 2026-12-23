# Prism Gateway — threat model review (DRAFT)

> **DRAFT. Not a review record yet.** The team that built the controls prepared this walk-through to make the review faster. Work package 7.7 and design 10 §9 require the review itself to be carried out by a reviewer who did not build the controls, starting with credentials, tenancy and the guard on tenants' endpoints.
>
> The reviewer must:
>
> - Confirm or correct every row against the code and the tests.
> - Run the full Security tier on the release candidate.
> - Grade each finding.
> - Record each finding's closure.
> - Sign the record below.
>
> Until then, this file is not evidence for release criterion 6, which requires the signed record.

| | |
|---|---|
| Component | Prism Gateway (`Prism-Gateway/src`) |
| Built state reviewed | `master` at 1ef9f0c2, plus uncommitted work in progress on 2026-12-23 |
| Threat model | [design 06, section 13](../../../../design/Prism-Gateway/design/06-tenancy-and-security.md#13-threat-model), T1–T17 |
| Prepared | 2026-12-23, by the implementation team |
| Reviewer | *(to be named: someone who did not build the controls)* |
| Security tier on the candidate | *(to be run: `./build.ps1 test-security` and `./build.ps1 test-integration`, with the result attached)* |

**How to read the table.**

- **Control:** what the built code does.
- **Proved by:** test classes and, where one test is the proof, its method. Each name is a real class under `Prism-Gateway/tests` or a suite in `Prism.Gateway.Conformance`. The layer and inventory tests are also listed, generated, in [isolation-layers](../../../docs/reference/isolation-layers.md) and [inventories](../../../docs/reference/inventories.md).
- **Residual risk:** what the control does not stop, or what is not yet proved. Each draft finding (**F-n**) is listed again at the end.

## The walk

| # | Threat | Control in the built component | Proved by | Residual risk |
|---|---|---|---|---|
| T1 | A tenant reads another tenant's usage, settings or counters through a crafted or guessed identifier | The six layers of design 06 §3: tenant in every request; per-tenant keys in the process; the tenant first in every store operation; the transaction-local `prism.tenant_id`; four forced policies on every tenant table; an application role without `BYPASSRLS`. Another tenant's thing answers as unknown | `InMemoryTenancyConformance`, `PostgreSqlTenancyConformance` (`TCK-GATEWAY-TENANCY`, including `The_answer_for_another_tenants_identifier_equals_that_for_one_that_does_not_exist` and the raw-SQL cases), `RowLevelSecurityTests`, `TenantArgumentRuleTests`, `CrossTenantOperationTests`, `ConformanceKitSelfTests.The_tenancy_suite_fails_a_store_that_ignores_the_tenant` | Low. **F-1:** the conformance kit does not yet fail a schema with a table that lacks its policies, or a role that can bypass row-level security (WP-4.4 asks for both). The checks exist only as PostgreSQL integration tests, so a third-party SQL adapter is not held to them |
| T2 | A tenant's call goes out under another tenant's credential | No ambient tenant; `ModelClientCache` is keyed by tenant, connection, connection version, model, capture choice and settings version; only the cache calls a provider's factory; the secret provider is always given the tenant | `TenantClientIsolationTests`, `SingleFactoryCallerRuleTests.Only_the_client_cache_calls_a_providers_factory`, `TenantRequiredTests`, `ConnectionPrecedenceTests` | Low |
| T3 | A tenant's endpoint points at the deployment's own network, or at a cloud metadata address | `IEndpointGuard` at the settings write, at client build and for each resolved address at connect; the address checked is the address used; no redirects; `DenyTenantEndpointsGuard` refuses every tenant endpoint when the host registers none; a guard that throws or exceeds 2 s blocks | `EndpointGuardTests` (four cases, including `The_address_connected_to_is_the_address_checked` and `A_client_for_an_endpoint_follows_no_redirect`), `FailClosedTests` (`guard` row), `TransportSecurityTests` | Medium, and the operator's: the gateway ships no guard that permits public addresses, so a host that allows tenant endpoints writes its own. A permissive guard is outside the gateway's control. **F-2:** the documentation gives an example guard; a tested reference guard (public unicast addresses, port 443) would lower the risk |
| T4 | A tenant's settings name a secret of the deployment, and an endpoint of the tenant's own, so that the secret is sent to the tenant | The secret provider is given the tenant. `ConfigurationSecretProvider` reads a tenant's reference only under `Prism:Gateway:Secrets:Tenants:<tenant>:` | `ConnectionPrecedenceTests.An_overlay_keeps_the_deployments_endpoint_and_settings_and_takes_the_tenants_credential`, `ConnectionCheckTests` (the check uses the tenant's credential) | **F-3, open:** no test asserts the negative case: a tenant's connection whose `Credential` names a deployment secret, with a tenant endpoint, does not receive the deployment's value. The control is by construction in the default provider. A host's own `ISecretProvider` must honour the tenant argument, and nothing proves it does: the connection-source suite has no counterpart for secret providers |
| T5 | A credential leaks into a log, a span, a usage record, an audit record or an export | Settings hold `SecretReference`s; `SecretValue` masks itself; no record type has a field for a credential; `config explain` masks | `SecretCaptureTests` (a known credential through calls, failures and a check appears in no log, span, record, audit record or exception), `TelemetryShapeTests.No_credential_and_no_content_is_on_any_span`, `AuditCoverageTests`, `HealthCheckTests`, `CliTests` (masking) | Low. Exports are covered by record shape (no field); **F-4:** add the export ZIP to `SecretCaptureTests`' list of outputs |
| T6 | A runaway or hostile consumer exhausts a tenant's money or a provider's capacity | Quotas on tokens and cost per UTC day and month, with a warning at 80 %; per-tenant rate limits on a connection; attempt (120 s) and total (180 s) timeouts and request deadlines; retries bounded by attempts and the total | `QuotaChatClientTests`, `QuotaWarningTests`, `RateLimitingChatClientTests`, `TimeoutTests`, `DeadlineTests`, `RetryChatClientTests` | Medium, by design: the overshoot is the calls admitted within `MaxStaleness` (5 s) plus those in flight, and rate limits are per process (N instances give N times the rate). Both are documented in the operations guide |
| T7 | A tenant at its limits degrades the service of other tenants | Buckets, quota entries, counters and their rows are per tenant; no call waits for the ledger; one tenant's slow append does not hold another's | `TenantClientIsolationTests`, `RateLimitingChatClientTests.Two_tenants_have_separate_buckets`, `UsageRecorderTests.One_tenants_slow_append_does_not_hold_anothers`, `OptionalComponentFailureTests` | Low. Shared resources remain: the process's thread pool, the provider's own account limit and the database. A tenant can still consume a shared provider account's capacity up to its own limits |
| T8 | A provider package, or a dependency of one, is compromised | The core and the abstractions reference no provider SDK, database driver or web framework; provider and store packages do not reference one another; a provider receives only its own connections; central package versions; a known vulnerability fails restore (NU1903 as an error); licence allow-list | `PackageDependencyRuleTests` (three rules), `BuildSmokeTests`, `./build.ps1 licences` | **F-5, open:** package signing, the bill of materials and the vulnerability gate of the release (`release-check`, GW-NFR-SEC-1) are not yet recorded as passing. A compromised SDK inside its own provider package still sees that provider's credentials and content |
| T9 | A response, or text that a model read, carries instructions | The gateway passes content through, executes nothing, invokes no tools, adds nothing to instructions; tenant, credential, route and limits are fixed before the call | `ConsumerDecoratorTests.The_client_can_be_wrapped_with_a_function_invoking_client_and_tools_pass_through`, `ConsumerDecoratorTests.One_call_in_is_at_most_one_answer_out_and_the_callers_options_are_not_changed` | Low for the gateway; the risk is the consumer's, which must treat content as data. Nothing in the pipeline reads a response to make a decision, by design (ADR-020) |
| T10 | Prices are tampered with, to hide spend or to inflate it | The price table is operator configuration only; no management operation or tenant setting changes it; every record carries its price version; a change is audited (`prices.change`); an invalid table is rejected whole | `PriceTableTests.A_change_is_seen_by_the_next_call_and_is_audited_and_an_invalid_reload_is_rejected_whole`, `PriceVersionTests`, `AuthorizationMatrixTests` | Low. Whoever can change the host's configuration can change prices; that is the operator's trust boundary |
| T11 | The ledger is rewritten | The application role cannot change the schema or update a record's amounts, model, time or outcome; counters move only in the append's transaction; deletion is audited | `DatabaseRoleTests.The_application_role_cannot_change_the_schema_or_rewrite_a_record`, `StoreConformance` cases `A_failed_append_changes_neither_records_nor_counters` and `An_append_adds_to_the_four_quota_counters` (in memory and PostgreSQL), `AuditCoverageTests` | Low against the application role. The owner role and a database administrator can rewrite anything. Records are not hash-chained |
| T12 | A tenant's settings widen its own rights | A write that widens is refused with `settings.exceeds_deployment`, naming the field; the rule is applied again on every read, so a lowered deployment clamps stored values | `SettingsNarrowingTests` (three cases) | Low |
| T13 | Content leaks into telemetry | Capture needs the operator's switch and the tenant's consent, and is part of the client cache key; the redactor runs before export; the instrumentation's switch is set by the gateway | `ContentCaptureTests` (both switches, and one tenant's consent does not open another's), `RedactionTests`, `TelemetryShapeTests.No_credential_and_no_content_is_on_any_span`, `SettingsNarrowingTests.Content_capture_needs_both_switches_and_widens_nothing_by_itself` | Low. With both consents, captured content is in the operator's telemetry backend, whose access control is outside the gateway |
| T14 | A caller without the right reads usage across tenants, or changes a tenant's settings | Named permissions checked through the host's `IGatewayAuthorizer` by the service itself; the default grants nothing; refusals and every cross-tenant read are audited; `GatewayManagementScope` has no public constructor | `AuthorizationMatrixTests` (three cases), `AuditCoverageTests`, `CrossTenantOperationTests`, `ServerManagementRouteTests`, `FailClosedTests` (`authorizer` and `audit` rows) | Low in the library. In the reference host, permissions come from `prism_permission` claims of the bearer token, so the identity provider's issuance is the boundary. The management routes are off by default |
| T15 | The database credential of the application role is stolen | Row-level security stops a query that names no tenant; the role cannot change the schema or rewrite records; the database holds no content or credential; the credential can come from the secret provider; the connection requires `SSL Mode=VerifyFull` unless `AllowInsecureTransport` | `DatabaseRoleTests`, `SchemaGuardTests.A_matching_schema_starts_and_a_role_that_can_bypass_row_level_security_is_refused`, `RowLevelSecurityTests`, `PostgreSqlTenancyConformance.With_no_session_setting_nothing_is_returned_and_nothing_is_written` | Medium, as design 06 states: a holder of the role who sets `prism.tenant_id` on purpose reads and writes that tenant's usage, quotas and settings. **F-6, open:** no test proves that a PostgreSQL connection string without TLS verification is refused at start-up when `AllowInsecureTransport` is false. The integration tests run with it true |
| T16 | A retried or repeated flush counts usage twice, and refuses a tenant early | An append is idempotent by record id; counters move only with inserted rows | `StoreConformance.A_record_appended_twice_is_counted_once` (in memory and PostgreSQL), `ConformanceKitSelfTests.The_store_suite_fails_a_ledger_that_counts_a_duplicate_twice`, `UsageRecorderTests.A_ledger_that_throws_fails_no_call_and_a_failed_append_is_retried_and_then_dropped` | Low |
| T17 | A flood of calls fills the recorder and hides other tenants' usage | The channel is bounded; a call waits at most 50 ms for room, then the record is dropped, counted (`prism.gateway.usage.dropped`) and logged; the store health check turns Degraded; the flooding tenant meets its rate limit and quota first | `UsageRecorderTests.A_full_channel_delays_a_call_by_at_most_the_maximum_wait_then_drops_and_counts`, `HealthCheckTests.The_store_check_is_healthy_then_degraded_after_dropped_records_and_no_store_means_no_check`, `UsageLossTests` | Medium: a dropped record can be another tenant's, so its usage is under-counted and its quota is checked against less than it used. This is detected (metric, health), not prevented. An operator alert on the metric is required, and the operations guide says so |

## Controls that span threats

| Control | Proved by |
|---|---|
| Every check fails closed, on a throw and on a timeout: settings, connection source, quota, secret, guard, redactor, authoriser, audit | `FailClosedTests` (16 cases; the inventory is generated into [inventories](../../../docs/reference/inventories.md)) |
| Every call that leaves the process has a timeout | `TimeoutInventory` in the source, published in [inventories](../../../docs/reference/inventories.md). **F-7:** `TimeoutCoverageTests`, which WP-5.5 asks for and which holds every I/O interface to a row, is not yet in the test sources (the release report of 2026-12-23 lists it as missing) |
| Nothing leaves the deployment but calls to configured providers and the store | `EgressInventoryTests.The_hosts_connected_to_are_exactly_the_configured_providers`; `tools/prism-gateway-docs.py --check` fails when a file of `src/` opens a connection, or names an address, that the egress inventory does not list. **F-8:** the second case of WP-5.5, every feature working with the network closed except the scripted endpoint and the database, is not a test yet |

## Draft findings

The reviewer assigns each severity.

| # | Threat | Finding | Proposed severity | Closure |
|---|---|---|---|---|
| F-1 | T1 | The conformance kit does not fail a schema without policies or a role with `BYPASSRLS`; only PostgreSQL integration tests check them | Medium | *(proposed closed, for the reviewer: `SchemaInspector`, `TwoTenantSeed` and `DatabaseTenancyConformance` in the kit; `DatabaseConformanceKitSelfTests` show it fails a table without forced row-level security or its four policies and a role with `BYPASSRLS`)* |
| F-2 | T3 | No tested reference guard for hosts that allow tenant endpoints | Low | *(proposed closed, for the reviewer: `PublicEndpointGuard`, with `PublicEndpointGuardTests`: 69 cases, including a public name that resolves to loopback and a metadata endpoint refused at the settings write)* |
| F-3 | T4 | No negative test that a tenant's reference cannot resolve a deployment secret; no conformance suite for host secret providers | Medium | *(proposed closed, for the reviewer: `TenantSecretScopeTests`; `SecretProviderConformance` in the kit. Found and fixed: the default provider matched a tenant's section ignoring case)* |
| F-4 | T5 | The tenant export is not among the outputs `SecretCaptureTests` inspects | Low | *(proposed closed, for the reviewer: `SecretCaptureTests` now exports the tenant after the calls and searches every file of the ZIP)* |
| F-5 | T8 | Signing, bill of materials and the release vulnerability gate not yet passing | High for release | *(open)* |
| F-6 | T15 | No test that a PostgreSQL connection without verified TLS is refused | Medium | *(proposed closed, for the reviewer: `DatabaseTransportTests`. Found and fixed: a host's own `NpgsqlDataSource` was not checked)* |
| F-7 | — | `TimeoutCoverageTests` missing | Medium | *(proposed closed, for the reviewer: `TimeoutCoverageTests` and `TimeoutInventory`)* |
| F-8 | — | The closed-network case of the egress test missing | Low | *(proposed closed, for the reviewer: `EgressInventoryTests` closed-network case, which runs the reference host image on a Docker `--internal` network and exercises every route)* |

## Sign-off

| Role | Name | Date | Signature |
|---|---|---|---|
| Independent reviewer | | | |
| Component owner | | | |

When this record is signed:

1. The reviewer renames this file `security-review-<version>.md`.
2. The reviewer removes the DRAFT banner.
3. The reviewer stores the file with the release.
