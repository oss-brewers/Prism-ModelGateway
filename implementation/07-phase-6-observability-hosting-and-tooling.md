# Phase 6 — Observability, hosting and tooling

**Goal.** What an operator and a developer need around the engine: traces, metrics and logs under the suite's names, health checks, the command-line tool, the optional server package and its reference host, record and replay, samples and documentation.

**Milestone.** M6 — Operable.

**Effort.** 9.5 engineer-weeks in 8 work packages.

**Entry criteria.** Phases 1 to 3 are complete. Work packages 6.3 and 6.5 need phase 4 and work package 5.3. The server package is a Should, and open question 6 of the requirements asks whether it is in version 1.0: work packages 6.4 and 6.5 are the ones to drop if the answer is no.

**Exit criteria.**

1. One trace shows a request with its attempts and its fallbacks beneath the caller's own span, with the tenant and the caller's tags.
2. The list of instruments and the span shape match their committed snapshots, and the names are those of the suite contract.
3. An operator can migrate a database, check a connection and print a usage report with the tool alone.
4. A client written for OpenAI's API completes a chat call, a streamed chat call and an embedding call against the server package, under the same quotas, rate limits and accounting as a library call.
5. The quick start of the documentation is the code of the sample, and the sample runs in the pipeline.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 6.1 | Traces, metrics and logs | L | 3.1, 1.9, 1.10 |
| 6.2 | Health checks | S | 4.3, 2.6 |
| 6.3 | The command-line tool | M | 5.3, 4.2 |
| 6.4 | The server package: model routes | L | 3.6, 5.2 |
| 6.5 | The server package: management routes and the reference host | M | 6.4, 5.3 |
| 6.6 | Record and replay | S | 0.6 |
| 6.7 | Samples and the quick start | S | 2.3, 3.5 |
| 6.8 | Documentation | L | all of the above |

---

### WP-6.1 — Traces, metrics and logs

**Requirements:** GW-OBS-1, GW-OBS-2, GW-OBS-3, GW-PLT-8; design 07 §1 to §4 · **Depends on:** WP-3.1, WP-1.9, WP-1.10 · **Size:** L

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Diagnostics`)

| Type | Responsibility |
|---|---|
| `GatewayTelemetry` | The activity source and the meter named `Prism.Gateway`, on the diagnostics types of .NET only. `AddPrismGatewayInstrumentation` adds them to a host's tracer and meter providers. The gateway registers no exporter |
| Spans | `prism.gateway.call` for a request, a child of the caller's current activity, with the suite's attributes and the gateway's. Beneath it the spans of `Microsoft.Extensions.AI`, one for each attempt. A `rerank` span that the gateway emits itself. Events for a retry, a fallback and a wait. A refusal before any provider has a call span with the code and no attempt (GW-OBS-1) |
| Tags as attributes | The run and the session as `prism.run.id` and `prism.session.id`; agent, step, user and resource as `prism.gateway.tag.*`; the values of `Extra` are not written |
| Instruments | The thirteen instruments of design 07 §3 with their units and dimensions. The tenant is a dimension only when `Prism:Gateway:Telemetry:MetricsByTenant` is true. Run, session and user are never dimensions (GW-OBS-2) |
| Logs | Source-generated messages with stable event identifiers, and a scope that carries the tenant, the connection, the model, the feature, and the run and session where present. A failed call is logged once. No credential and no content (GW-OBS-3) |
| `GatewayTelemetryNames` | The names that the suite contract fixes, as constants that a test compares with the contract (GW-PLT-8) |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `TelemetryShapeTests` | Component | the span tree of a call, of a call with a retry and a fallback, of a streamed call and of a refused call matches the snapshot · the call span is a child of the caller's activity · the attempt spans follow the generative AI conventions · the tags of the request are on the span · no credential is on any span |
| `MetricNamesTests` | Component | every instrument, unit and dimension matches the committed list · the tenant dimension appears only with the option · a metric is recorded whether or not the usage record reaches the ledger |
| `LogScopeTests` | Component | every log record of a call carries the tenant and the trace identifier · event identifiers are unique and stable · a failed call is logged once |
| `SuiteContractNamesTests` | Unit | the service name, the three suite attributes, the metric prefix and the configuration root equal the suite contract's |

Extraction: `TelemetryShapeTests` starts from the test of the same name in Prism-RAG's module.

**Coverage:** core thresholds · **Verify:** `test-component`, `test-parity`

**Done when:** exit criteria 1 and 2 hold; the committed lists are the ones the documentation publishes.

---

### WP-6.2 — Health checks

**Requirements:** GW-OBS-4; design 07 §6 · **Depends on:** WP-4.3, WP-2.6 · **Size:** S

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Diagnostics`)

| Type | Responsibility |
|---|---|
| `AddPrismGatewayStore()` | The check `prism-gateway-store`: healthy, degraded and unhealthy as the table of design 07 §6 says, including a ledger that is being retried, dropped records in the last five minutes, and fewer than two months of partitions |
| `AddPrismGatewayConnection(name, tenant)` | Opt-in. Runs the connection check of WP-2.6, with its result cached for 60 seconds |
| Rules | A timeout for each check. No connection string, endpoint of a tenant or credential in a description. Nothing is added to liveness |

**Tests** — `tests/Prism.Gateway.Tests`, `tests/Prism.Gateway.IntegrationTests`

| Test class | Tier | Cases |
|---|---|---|
| `HealthCheckTests` | Component, Integration | each status of each check, with its cause · no store means no store check · a probe every second calls the provider once a minute · a slow store times the check out · no description holds a secret |

**Coverage:** core thresholds · **Verify:** `test-component`, `test-integration`

**Done when:** an orchestrator can use the store check for readiness, and an operator can watch a connection without spending tokens.

---

### WP-6.3 — The command-line tool

**Requirements:** GW-DX-4; design 07 §8 · **Depends on:** WP-5.3, WP-4.2 · **Size:** M

**Code** — `src/Prism.Gateway.Cli` (`prism-gateway`, a .NET tool)

| Command | Responsibility |
|---|---|
| `prism-gateway migrate [--dry-run]` | Runs `GatewayMigrator` with the owner's connection |
| `prism-gateway connections check <name> [--tenant <id>]` | The connection check, as a tenant |
| `prism-gateway models list <connection> [--tenant <id>]` | The models of a connection with their descriptors |
| `prism-gateway usage report --from --to [--tenant] [--by]` | Sums from the ledger as a table, CSV or JSON |
| `prism-gateway usage purge` | Runs the retention service once |
| `prism-gateway config explain` | Validates a configuration, and prints each effective value with its source and each error with its fix |
| `prism-gateway tenants export <id> --out <folder>`, `tenants delete <id>` | Export and deletion |
| `CliHost` | Exit codes 0, 1 and 2; text and `--json` output; the principal `system:prism-gateway-cli` with the operator's name from `--as` in the audit record; no secret in any output |

**Tests** — `tests/Prism.Gateway.Cli.Tests`, `tests/Prism.Gateway.IntegrationTests`

| Test class | Tier | Cases |
|---|---|---|
| `CliTests` | Component, Integration | each command parses its options · an unknown option exits with 2 · `migrate` on an empty database, and `--dry-run` changes nothing · a connection check prints its result and exits 1 on a failure · a usage report as table, CSV and JSON · `config explain` reports the errors start-up reports and prints no secret · management commands go through the same permissions and audit as the library |

**Coverage:** adapter thresholds · **Verify:** `test-component`, `test-integration`

**Done when:** exit criterion 3 holds.

---

### WP-6.4 — The server package: model routes

**Requirements:** GW-SRV-1, GW-SRV-2; design 07 §7 · **Depends on:** WP-3.6, WP-5.2 · **Size:** L

**Code** — `src/Prism.Gateway.Server` (`Prism.Gateway.Server`)

| Type | Responsibility |
|---|---|
| `MapPrismGateway` | Maps `POST /v1/chat/completions`, `POST /v1/embeddings` and `GET /v1/models` on a host's ASP.NET Core application |
| `OpenAiWireMapper` | Between the JSON of OpenAI's API and the types of `Microsoft.Extensions.AI`: messages, tools and tool choices, JSON schema output, image parts, stop sequences, usage; server-sent events for a stream, ending with the usage and `[DONE]`; `float` and `base64` embeddings |
| `ITenantFromPrincipal` | The host's mapping from an authenticated caller to a tenant. A request with no tenant is refused with 401. The tenant never comes from a header or the body (GW-SRV-2) |
| The request | The model field as a reference, `route:<name>` or an alias. The feature, lane, run, session and deadline from the `X-Prism-*` headers, each bounded as design 07 §7 says. The user is the authenticated subject |
| Errors | The error object of the API with the stable code and `retryable`; statuses by code, with `Retry-After` on 429 |
| Limits | `MaxRequestBytes`; `MaxConcurrentStreamsPerCaller`; a client that goes away cancels the call |
| Policy | A route builds a `ModelRequest` and calls `IModelGateway`. There is no path around the pipeline |

**Tests** — `tests/Prism.Gateway.Server.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `ServerChatRouteTests` | Component | a whole response and a stream in the wire form · tools, a tool choice, JSON schema and an image part round-trip · the usage is in the body and the gateway's usage in the header and the last event · each error code with its status · a request above the size limit is refused · a client that disconnects cancels the provider call |
| `ServerEmbeddingRouteTests` | Component | one and many inputs · both encodings · the dimensions option · errors |
| `OpenAiClientCompatibilityTests` | Component | the vendor's .NET client, pointed at the test server, completes a chat call, a streamed chat call with a tool call, and an embedding call · quotas and rate limits apply as for a library call |
| `ServerTenantResolutionTests` | Component | the tenant comes from the credential · a tenant named in a header or the body is ignored · an unauthenticated request is 401 · a caller of one tenant cannot list or use another tenant's models |

**Coverage:** adapter thresholds · **Verify:** `test-component`, `api-baseline`

**Done when:** exit criterion 4 holds.

---

### WP-6.5 — The server package: management routes and the reference host

**Requirements:** GW-SRV-3, GW-SRV-4; design 07 §7 · **Depends on:** WP-6.4, WP-5.3 · **Size:** M

**Code** — `src/Prism.Gateway.Server`, `src/Prism.Gateway.Host`

| Type | Responsibility |
|---|---|
| The management routes | The table of design 07 §7: settings (with `If-Match` on the version), quotas, a connection check, usage and sums for a tenant, sums across tenants, export and deletion. Each calls the member of `IGatewayAdministration` or `IUsageReader` it names, with the authenticated caller. Mapped only when asked for, and on a port of their own where the host chooses |
| The OpenAPI document | Generated at build for both sets of routes, committed, and compared by a gate |
| `Prism.Gateway.Host` | The reference host: maps the routes, adds the PostgreSQL stores and the three providers, authenticates bearer tokens from an identity provider that configuration names, and reports under the service name `prism-gateway`. A Could (GW-SRV-4) |
| The image | A container image of the reference host that runs as a non-root user, built and scanned by the pipeline |

**Tests** — `tests/Prism.Gateway.Server.Tests`, `tests/Prism.Gateway.IntegrationTests`

| Test class | Tier | Cases |
|---|---|---|
| `ServerManagementRouteTests` | Component | each route calls its member · each is refused with 403 without its permission and audited · a stale `If-Match` is 412 · management routes are absent unless mapped · the OpenAPI document matches the committed one |
| `AuthorizationMatrixTests` | Component | adds a row for each route (adds to WP-5.3) |
| `ReferenceHostImageTests` | Integration | the image starts with PostgreSQL and a scripted provider · it runs as a non-root user · readiness follows the store check · a chat call through it is in the ledger |

**Coverage:** adapter thresholds · **Verify:** `test-component`, `test-integration`

**Done when:** a deployment can serve models over HTTP and administer tenants through the same permissions as the library.

---

### WP-6.6 — Record and replay

**Requirements:** GW-TST-2; design 10 §4 · **Depends on:** WP-0.6 · **Size:** S

**Code** — `src/Prism.Gateway.Testing`

| Type | Responsibility |
|---|---|
| `Cassette` | A readable file of exchanges: each request's messages and options, and the response or the updates of a stream with usage |
| `RecordingChatClient` | Records the exchanges of a run against a real provider. A cassette passes the redactor before it is written, and a known secret pattern stops the recording |
| `ReplayChatClient` | Replays by matching the request. A request that differs is a miss with a readable difference, never a silent pass |
| `RecordedEmbeddingGenerator` | Replays recorded vectors by text |
| `GatewayTestHost.WithCassette` | Runs a whole gateway from a cassette, so that a consumer's tests need no model and no network |

Extraction: starts from Prism-RAG's record and replay clients.

**Tests** — `tests/Prism.Gateway.Testing.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `CassetteTests` | Component | a recorded run replays with the same responses, whole and streamed · a changed request is a miss with the difference shown · a cassette round-trips through its file form · a secret pattern stops the recording · recorded vectors replay by text |

**Coverage:** adapter thresholds · **Verify:** `test-component`

**Done when:** a team can record once against a real model and run its tests offline afterwards.

---

### WP-6.7 — Samples and the quick start

**Requirements:** GW-DX-3; design 01 §5 · **Depends on:** WP-2.3, WP-3.5 · **Size:** S

**Code** — `samples/`, `tests/Prism.Gateway.SampleTests`

| Sample | Shows |
|---|---|
| `QuickStart` | A working chat client in no more than 10 lines of application code, for each of the three providers |
| `MultiTenant` | Two tenants with their own credentials, a permitted-model list, a quota and a rate limit |
| `UsageReport` | Reading usage and cost by model and feature, and a usage sink |
| `OverHttp` | The server package, called with the vendor's client |
| `ThirdPartyProvider` | Work package 2.7 |

Each sample has a README with what it needs, and runs with the scripted model by default, so that it needs no key to try.

**Tests** — `tests/Prism.Gateway.SampleTests`

| Test class | Tier | Cases |
|---|---|---|
| `QuickStartSampleTests` | Samples | the quick start builds and runs with the scripted model · its application code is at most 10 lines, counted by the test · the code in the documentation is the code of the sample, compared by the documentation build |
| `SampleTests` | Samples | each sample builds and runs to its expected end |

**Coverage:** n/a · **Verify:** `test-samples`

**Done when:** exit criterion 5 holds.

---

### WP-6.8 — Documentation

**Requirements:** GW-DX-2; design 07 §12 · **Depends on:** all of the above · **Size:** L

**Code** — `docs/` in the folder `Prism-Gateway`, and documentation comments in `src/`

| Item | Content |
|---|---|
| Quick start and concepts | Installation, the quick start for each provider, the concepts on one page |
| Guides | One for each area of section 7 of the requirements: asking for a model; connections and credentials; the catalogue; resilience; usage, cost and quotas; tenancy; security; storage; observability; testing; serving over HTTP; writing a provider; writing a store adapter |
| Reference | The public API from documentation comments; the error codes; the configuration keys; the metrics, spans and log events; the permissions and audit actions; the two inventories of WP-5.5. Each generated from the code and compared by a gate |
| Operations guide | Deployment shapes, migration and upgrade, rotating a credential, changing prices, reading usage, quotas and warnings, what each health status means, what per-process rate limiting implies with several instances |
| The documentation build | Compiled samples compile, links resolve, generated pages are current |

**Tests** — the documentation build

| Check | Tier | Cases |
|---|---|---|
| The documentation build | Gate | compiled samples compile · no broken link · generated references are current · every option, error code, instrument, permission and audit action is documented |
| Review | Review | a reader who was not on the project follows the quick start and each operations procedure on a clean machine; the record is kept (GW-DX-2) |

**Coverage:** n/a · **Verify:** `verify`, the documentation build

**Done when:** the review record exists with no open finding of the highest severity, and the documentation build is a required gate.
