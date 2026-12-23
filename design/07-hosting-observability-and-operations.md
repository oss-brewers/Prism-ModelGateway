# 07 — Hosting, Observability and Operations

This document specifies what an operator sees and runs: the names under which the gateway reports, its traces, metrics and logs, the configuration reference, health checks, the optional server package and its routes, the command-line tool, the shapes in which the gateway is deployed, upgrade, and the budgets for performance, reliability and scalability. It satisfies sections 7.10, 7.12 and 7.13 of the [requirements](../requirements/system-requirements.md), and GW-PLT-6, GW-PLT-8, GW-PLT-12, GW-EXT-5, GW-NFR-REL-1, GW-NFR-REL-2, GW-NFR-SCL-1 and GW-NFR-SCL-2.

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations. Numbers are proposals, to be confirmed against a prototype.

## 1. Names

The gateway uses the names of the Prism AI suite contract (GW-PLT-8).

| What | Name |
|---|---|
| Activity source and meter | `Prism.Gateway` |
| Span of a request | `prism.gateway.call` |
| Metrics | `prism.gateway.*`, and the `gen_ai.client.*` metrics of `Microsoft.Extensions.AI` |
| Attributes of the suite | `prism.tenant.id`, `prism.run.id`, `prism.session.id` |
| Attributes of the gateway | `prism.gateway.feature`, `prism.gateway.lane`, `prism.gateway.connection`, `prism.gateway.route`, `prism.gateway.attempts`, `prism.gateway.outcome` |
| Log categories | `Prism.Gateway`, then the area: `Prism.Gateway.Pipeline`, `Prism.Gateway.Usage`, `Prism.Gateway.Quotas`, `Prism.Gateway.Catalogue`, `Prism.Gateway.Stores` |
| Service name | `prism-gateway`, where the gateway runs as a host of its own. Embedded in a product, it reports under that host's service name |
| Configuration | Keys under `Prism:Gateway:` |

The gateway registers no exporter. A host adds the source and the meter to its own OpenTelemetry set-up, with one call:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddPrismGatewayInstrumentation())      // AddSource("Prism.Gateway")
    .WithMetrics(m => m.AddPrismGatewayInstrumentation());     // AddMeter("Prism.Gateway")
```

The two extension methods are in the core package and reference only the diagnostics types of .NET, so the core takes no dependency on an OpenTelemetry package.

## 2. Traces

The gateway emits a span for each attempt of a model call, following the OpenTelemetry generative AI semantic conventions, with the tenant and the caller's tags (GW-OBS-1).

| Span | Made by | One for | Attributes |
|---|---|---|---|
| `prism.gateway.call` | `UsageMeteringChatClient`, and its counterparts for embeddings and reranking | A request, across its attempts and its fallbacks | The suite's three, the gateway's six, `gen_ai.request.model` (the target), `gen_ai.response.model` (the model that answered), the token counts and the cost of the call, `error.type` with the stable code on failure |
| `chat <model>` | `OpenTelemetryChatClient` of `Microsoft.Extensions.AI` | An attempt | The `gen_ai.*` attributes of the conventions: operation, provider, request and response model, token usage, finish reasons |
| `embeddings <model>` | `OpenTelemetryEmbeddingGenerator` | An attempt on one batch | As above |
| `rerank <model>` | `UsageMeteringReranker` | A request | `Microsoft.Extensions.AI` has no instrumentation for reranking, so the gateway emits this span itself, with `gen_ai.operation.name` set to `rerank` and the count of documents |

| Rule | Detail |
|---|---|
| Parentage | `prism.gateway.call` is a child of the caller's current activity. In Prism-Agents that is the span of a step, so one trace shows a run, its steps, each model call and each attempt |
| Tags become attributes | `RunId` and `SessionId` of the request's tags are written as `prism.run.id` and `prism.session.id`. `Agent`, `Step`, `UserId` and `ResourceId` are written as `prism.gateway.tag.*`. The values of `Extra` are not written, because their cardinality is unknown |
| Retries and fallbacks | Each attempt is a span of its own beneath the call. A retry adds the event `prism.gateway.retry` with the delay and the code that caused it. A fallback adds `prism.gateway.fallback` with the model left and the model tried next |
| Waits | A wait for a rate limit is the event `prism.gateway.ratelimit.wait` with its duration |
| Refusals | A request that is refused before a provider is called (quota, capability, policy) has a `prism.gateway.call` span with the code and no attempt beneath it |
| Content (GW-SEC-5) | Prompt and response content reaches a span only when `Prism:Gateway:Telemetry:CaptureContent` is true and the tenant's settings allow it, and then only after the redactor for telemetry has run ([06](06-tenancy-and-security.md), section 9). The choice is part of the key of the cached pipeline, so one tenant's consent never opens another's content |
| Credentials | Never an attribute, an event or a status description (GW-SEC-1) |
| Sampling | The host's. The gateway makes no sampling decision |

## 3. Metrics

The gateway emits metrics for tokens, cost, latency, errors, retries, fallbacks, waits for rate limits and refusals by quota (GW-OBS-2).

| Instrument | Kind | Unit | What it counts |
|---|---|---|---|
| `prism.gateway.model.tokens` | Counter | `{token}` | Tokens as the provider reported them, with the dimension `prism.gateway.token.type`: `input`, `output`, `cached_input`, `cache_write`, `reasoning` |
| `prism.gateway.model.cost` | Counter | The currency code | The cost of calls that have a price, with the dimension `prism.gateway.currency` |
| `prism.gateway.model.errors` | Counter | `{attempt}` | Failed attempts, by `error.type` |
| `prism.gateway.model.retries` | Counter | `{retry}` | Retries, by the code that caused them |
| `prism.gateway.model.fallbacks` | Counter | `{fallback}` | Moves to the next model of a route |
| `prism.gateway.call.overhead` | Histogram | `s` | The time of a call that was spent in the gateway and not in the provider. It is the measure of GW-NFR-PERF-1 |
| `prism.gateway.ratelimit.waits` | Histogram | `s` | Time spent waiting for the gateway's own limit |
| `prism.gateway.ratelimit.refusals` | Counter | `{call}` | Interactive calls refused by the limit |
| `prism.gateway.quota.refusals` | Counter | `{call}` | Calls refused by a quota, by `prism.gateway.quota.kind` |
| `prism.gateway.quota.warnings` | Counter | `{warning}` | Warnings raised, once for a tenant, a quota and a period |
| `prism.gateway.usage.dropped` | Counter | `{record}` | Usage records that could not be queued or written, by `reason`: `channel_full`, `ledger_failed`, `shutdown` |
| `prism.gateway.usage.flush.duration` | Histogram | `s` | The duration of one flush of the recorder |
| `prism.gateway.clients.cached` | Up-down counter | `{client}` | Entries of the client cache |
| `gen_ai.client.token.usage`, `gen_ai.client.operation.duration` | Histograms | The conventions' | Emitted by `Microsoft.Extensions.AI` for each attempt |

| Dimension | On | Notes |
|---|---|---|
| `gen_ai.request.model`, `prism.gateway.connection`, `prism.gateway.feature`, `prism.gateway.lane` | Every instrument of a call | Bounded: the operator's models, connections and features |
| `gen_ai.operation.name` | Every instrument of a call | `chat`, `embeddings` or `rerank` |
| `prism.tenant.id` | Every instrument of a call, only when `Prism:Gateway:Telemetry:MetricsByTenant` is true | Off by default: the number of tenants is not bounded. With it off, usage by tenant is read from the ledger ([04](04-usage-cost-and-quotas.md), section 7) |
| Run, session, user and other tags | None | Never a metric dimension |

Metrics are recorded where the fact is known: tokens and cost by the metering decorator, errors and retries by the retry decorator, waits by the limiter. A metric is recorded whether or not a usage record reaches the ledger.

## 4. Logs

Logs are structured, go through `ILogger`, and carry the trace identifier and the tenant (GW-OBS-3, GW-PLT-6).

| Rule | Detail |
|---|---|
| Messages | Source-generated, with a stable event identifier and name for each. The list of events is part of the reference documentation |
| Scope | Every record written during a call carries `prism.tenant.id`, the connection, the model, the feature, and the run and session where the request has them. The trace and span identifiers come from the current activity |
| Levels | Debug: a retry, a wait, a cache build. Information: a change of settings, of prices or of a route; start-up and shutdown of the recorder. Warning: a quota warning, a dropped usage record, a fallback, a refused credential, a sink that failed. Error: a ledger that cannot be reached after its retries, a failed migration check |
| Never logged | A credential, a prompt, a response, a tool's arguments or results. A failure logs the stable code and the provider's request identifier |
| A failed call | Logged once, by the metering decorator, at the level Warning. The decorators beneath it do not log the same failure again |

## 5. Configuration reference

Every key is under `Prism:Gateway:`. Each section binds to an options class that is validated when the host starts, and each error names the setting and the fix (GW-EXT-5, GW-PLT-6). The document named in the last column defines the keys of a section; this table is the index.

| Section | Holds | Read | Defined in |
|---|---|---|---|
| `Tenancy` | `Mode` (`SingleTenant` or `MultiTenant`), `AllowTenantConnections` (true), `AllowTenantInsecureTransport` (false), `SettingsCacheExpiry`, `ClientIdleExpiry` (30 min), `MaxCachedClients` (10,000) | At start-up | [06](06-tenancy-and-security.md), sections 1 and 2; [03](03-providers-and-catalogue.md), section 4 |
| `Connections:<name>` | `Provider`, `Endpoint`, `Credential`, `AllowInsecureTransport`, `Settings:*`, `Parameters`, `Retry:*`, `EmbeddingBatch` | At start-up | [03](03-providers-and-catalogue.md), section 2 |
| `Catalogue:<connection>/<model>` | `Kind`, `Capabilities`, `ContextWindow`, `MaxOutputTokens`, `EmbeddingDimensions`, `TokenizerId`, `Parameters` | On change | [03](03-providers-and-catalogue.md), section 5 |
| `Routes:<name>` | An ordered list of model references | On change | [03](03-providers-and-catalogue.md), section 7 |
| `Defaults:<Kind>` | A model reference or a route name for `Chat`, `Embedding`, `Rerank` | On change | [03](03-providers-and-catalogue.md), section 7 |
| `Prices:<connection>/<model>` | Prices per million tokens: input, cached input, cache write, output | On change | [04](04-usage-cost-and-quotas.md), section 4 |
| `Currency` | The currency of every price and cost | At start-up | [04](04-usage-cost-and-quotas.md), section 4 |
| `Retry` | `MaxAttempts` (4), `BaseDelay` (1 s), `MaxDelay` (30 s), `AttemptTimeout` (120 s), `TotalTimeout` (180 s) | At start-up | [02](02-call-pipeline.md), section 5 |
| `RateLimits` | `InteractiveMaxWait` (2 s), `OutputEstimate`, `Connections:<connection>:RequestsPerMinute` and `TokensPerMinute` | At start-up | [02](02-call-pipeline.md), section 8 |
| `Quotas` | `Enabled`, `Defaults`, `MaxStaleness` (5 s), `ReadTimeout` (2 s), `WarningShare` (0.8) | At start-up | [04](04-usage-cost-and-quotas.md), section 9 |
| `Usage` | `Capacity` (10,000), `BatchSize` (100), `FlushInterval` (2 s), `MaxWait` (50 ms), `FlushConcurrency` (4), `ShutdownTimeout` (10 s), `RetentionMonths`, `DailyRetentionMonths` | At start-up | [04](04-usage-cost-and-quotas.md), sections 5 and 11 |
| `Secrets` | `MaxAge` (5 min); values for the default provider, which reads configuration | At start-up; values on change | [06](06-tenancy-and-security.md), section 6 |
| `Stores` | `InMemory:MaxRecordsPerTenant`; `PostgreSql:ConnectionString`, `CommandTimeout`, `AllowInsecureTransport` | At start-up | [05](05-data-design.md), sections 5 and 7 |
| `Telemetry` | `CaptureContent` (false), `MetricsByTenant` (false) | At start-up | Sections 2 and 3 |
| `Redaction` | `Outbound` | At start-up | [06](06-tenancy-and-security.md), section 9 |
| `Server` | `Enabled` routes, `MaxRequestBytes` (10 MB), `MaxConcurrentStreamsPerCaller` (32), `ModelAliases` | At start-up | Section 7 |

| Rule | Detail |
|---|---|
| A minimal configuration | None. `AddPrismGateway` with a provider's builder method and a credential in configuration is a working gateway (GW-DX-1) |
| Validation | Every error is reported at once, not the first only. The process does not start with an invalid configuration |
| Cross-checks | A route names connections that exist. A price names a model the catalogue can describe. A default names a model of its kind. A connection's provider is registered |
| Explaining | `prism-gateway config explain` prints each effective value with its source and each error with its fix, and prints no secret (section 8) |
| What a tenant can set | Not configuration: a tenant's settings are data in the tenant settings store, written through `IGatewayAdministration` ([06](06-tenancy-and-security.md), section 2) |

## 6. Health checks

The gateway contributes .NET health checks for its store, and on request for a connection (GW-OBS-4, a Should).

```csharp
builder.Services.AddHealthChecks()
    .AddPrismGatewayStore()                                     // tags: "ready"
    .AddPrismGatewayConnection("anthropic", tenant: "default"); // opt-in, one for each named connection
```

| Check | Healthy | Degraded | Unhealthy |
|---|---|---|---|
| `prism-gateway-store` | The store answers a bounded query, and the schema version is one the code supports | The ledger failed its last flush and is being retried; fewer than two months of partitions of `usage_records` remain; usage records were dropped in the last five minutes | The store cannot be reached; the schema version is not supported |
| `prism-gateway-connection:<name>` | The connection check of [03](03-providers-and-catalogue.md), section 11 succeeded | The endpoint answered and the last check was slower than 5 s | The endpoint cannot be reached, or the credential is refused |

| Rule | Detail |
|---|---|
| No store | With no store registered, the store check is not added |
| Cost | A connection check sends no prompt. Its result is cached for 60 seconds, so a probe that runs every few seconds does not call the provider each time |
| Timeouts | Each check has a timeout of 5 s for the store and 10 s for a connection (GW-NFR-REL-2) |
| What a check reveals | A status and a stable code. No connection string, endpoint of a tenant or credential |
| Liveness | The gateway adds nothing to liveness. A provider that is down does not make the host unhealthy by default: connection checks are opt-in, and a host tags them as it sees fit |

## 7. The server package

The gateway is a library first (decision G2). `PrismAI.Gateway.Server` is an optional package for callers that are not .NET code, and for a deployment that wants one point through which model traffic leaves. It is a Should, and open question 6 of the requirements asks whether it is in version 1.0.

```csharp
var app = builder.Build();
app.MapPrismGateway(o => o.RequireAuthorization("gateway"));    // the host's authentication and policy
```

**Model routes (GW-SRV-1).** They have the form of OpenAI's API, so that a client written for that API works against the gateway under the same policy.

| Route | Behaviour |
|---|---|
| `POST /v1/chat/completions` | A chat call. With `stream: true` the response is server-sent events, forwarded update by update, ending with the usage and `[DONE]`. Tools, tool choices, JSON schema output and image parts are mapped to and from the types of `Microsoft.Extensions.AI` |
| `POST /v1/embeddings` | An embedding call, with `float` and `base64` encodings |
| `GET /v1/models` | The models the caller's tenant may use, from the catalogue |

| Rule | Detail |
|---|---|
| The model field | A model reference `connection/model`, a route written `route:<name>`, or an alias from `Prism:Gateway:Server:ModelAliases` |
| Authentication and tenant (GW-SRV-2) | The host's schemes authenticate every request. The tenant is resolved from the credential by a `ITenantFromPrincipal` that the host registers, and never from a header or the body that the caller controls. A request with no tenant is refused with 401 |
| The use | The feature is `http`, or the value of the header `X-Prism-Feature` where the host allows it. The lane comes from `X-Prism-Lane`, and is interactive by default. The run and the session come from `X-Prism-Run-Id` and `X-Prism-Session-Id`. The user is the authenticated subject |
| The deadline | `X-Prism-Timeout-Ms` sets `ModelRequest.Deadline`, bounded by the deployment's total timeout |
| Usage | The response carries the provider's token counts in the fields of the API, and the gateway's usage (cost, attempts, the model that answered) in the header `X-Prism-Usage` for a whole response and in the last event of a stream |
| Errors | The JSON error object of the API, with the stable code in `error.code` and `retryable` beside it. Status by code: `model.auth_failed` 502, `model.rate_limited` and `quota.exceeded` 429 with `Retry-After`, `model.timeout` 504, `model.unavailable` 502, `model.bad_request` and `model.capability_missing` 400, `model.unknown` 404, `model.not_permitted` 403, `gateway.unavailable` 503, `gateway.forbidden` 403 |
| Limits | A request body of at most `MaxRequestBytes`. At most `MaxConcurrentStreamsPerCaller` open streams for one caller. A client that goes away cancels the call |
| Policy | The same pipeline as a library call: quotas, rate limits, retry, fallback, usage. The server adds no path around it |

**Management routes (GW-SRV-3).** Each calls the member of `IGatewayAdministration` or `IUsageReader` that it names, with the authenticated caller, so each needs its permission (GW-SEC-7) and is audited where the member is ([06](06-tenancy-and-security.md), sections 5 and 10).

| Route | Member | Permission |
|---|---|---|
| `GET /manage/tenants/{tenant}/settings` | `GetSettingsAsync` | `gateway.settings.read` |
| `PUT /manage/tenants/{tenant}/settings` with `If-Match` on the version | `UpdateSettingsAsync` | `gateway.settings.write` |
| `GET` and `PUT /manage/tenants/{tenant}/quotas` | `GetQuotasAsync`, `UpdateQuotasAsync` | `gateway.settings.read`, `gateway.settings.write` |
| `POST /manage/tenants/{tenant}/connections/{name}/check` | `CheckConnectionAsync` | `gateway.connections.check` |
| `GET /manage/tenants/{tenant}/usage` and `/usage/sums` | `IUsageReader.QueryAsync`, `SumAsync` | `gateway.usage.read` |
| `GET /manage/usage/sums` | `IUsageReader.SumAllTenantsAsync` | `gateway.usage.read_all_tenants` |
| `POST /manage/tenants/{tenant}/export`, `DELETE /manage/tenants/{tenant}` | `ExportTenantAsync`, `DeleteTenantAsync` | `gateway.tenants.export`, `gateway.tenants.delete` |

Management routes are mapped only when `MapPrismGateway` is asked for them, and a host can map them on a port of their own. An OpenAPI document of both sets of routes is generated at build and committed.

**The reference host (GW-SRV-4, a Could).** A small ASP.NET Core application that maps the routes, adds the PostgreSQL stores and the three providers, and authenticates with bearer tokens from an identity provider that configuration names. It is published as a container image that runs as a non-root user. It is the one form in which the gateway reports under the service name `prism-gateway`.

## 8. The command-line tool

`prism-gateway` is a .NET tool in the package `PrismAI.Gateway.Cli` (GW-DX-4, a Should). It reads the same configuration as a host, with the owner's connection string for commands that change the schema.

| Command | Does |
|---|---|
| `prism-gateway migrate [--dry-run]` | Applies the pending migrations of `prism_gateway` under the owner role, and creates the monthly partitions ([05](05-data-design.md), section 6). `--dry-run` prints the scripts it would run |
| `prism-gateway connections check <name> [--tenant <id>]` | The connection check of [03](03-providers-and-catalogue.md), section 11, for a tenant |
| `prism-gateway models list <connection> [--tenant <id>]` | The models of a connection with their descriptors |
| `prism-gateway usage report --from <date> --to <date> [--tenant <id>] [--by model,feature,day]` | Sums from the ledger as a table, CSV or JSON. Without a tenant it reads across tenants |
| `prism-gateway usage purge` | Removes records past their retention ([04](04-usage-cost-and-quotas.md), section 11) |
| `prism-gateway config explain` | Validates a configuration and prints each effective value with its source |
| `prism-gateway tenants export <id> --out <folder>`, `tenants delete <id>` | Export and deletion of all that the gateway holds for a tenant ([05](05-data-design.md), section 8) |

| Rule | Detail |
|---|---|
| Who is the caller | The tool acts as the principal `system:prism-gateway-cli`, with the operator's name from `--as` recorded in the audit record. Operations go through `IGatewayAdministration` and `IUsageReader`, so the same permissions and audit apply. The deployment grants that principal what its operators may do |
| Exit codes | 0 success, 1 failure, 2 invalid usage |
| Output | Text for a person, `--json` for a script. No secret is printed by any command |
| Shared migrations | The migration set is an embedded resource of the PostgreSQL store package, so the tool of Prism-Agents or a suite migrator can apply it too |

## 9. Deployment shapes

| Shape | What runs | Stores | Suits |
|---|---|---|---|
| Embedded in one product | A host process with one product and the gateway | In memory, or none (GW-STO-5) | A developer's machine, a single-user tool, a test (GW-DX-1) |
| One process, several products | One host with Prism-RAG, Prism-Agents and Prism AI Workflow. One call of `AddPrismGateway`, one set of connections, one ledger (GW-PLT-12) | PostgreSQL, the schema `prism_gateway` beside the products' schemas | The suite's Minimal profile |
| Several processes, one ledger | Instances of one or more hosts, each with the gateway embedded | PostgreSQL, shared | A scaled-out deployment |
| A host of its own | The reference host of section 7, in front of the providers | PostgreSQL | Callers that are not .NET; one point of egress |

**Several products in one process (GW-PLT-12).** The second and later calls of `AddPrismGateway` add nothing and return the same builder. Each product names its feature in `ModelUse`, so the one ledger shows which product spent what. A product's builder calls that replace a host interface (`UseSecretProvider<T>` and the like) are refused when another registration is already present and differs, so that two products cannot silently override each other: the host's composition root decides.

**State in a process (GW-NFR-SCL-1).** A process keeps no state that another instance needs for a correct answer.

| State | Kept | Consequence with several instances |
|---|---|---|
| The ledger and the quota counters | In the store | Shared. A quota holds across instances, within the staleness bound of [04](04-usage-cost-and-quotas.md), section 9 |
| Tenant settings | In the store, cached for a bounded time | A change reaches every instance within `SettingsCacheExpiry` |
| Usage records not yet flushed | In the process, for at most the flush interval | A crash loses at most that interval (GW-NFR-REL-3) |
| Rate-limit buckets | In the process | Each instance enforces the limit on its own traffic. With n instances a tenant can reach n times the configured rate. An operator who needs the exact rate sets the limit to the wanted rate divided by the number of instances. A shared limiter is not in version 1.0 (open question 5 of the requirements) |
| The client cache | In the process | Each instance builds its own clients |

## 10. Upgrade

| Topic | Design |
|---|---|
| Versions | Semantic versioning. A suite release names one version of the gateway, and all three products build against it (GW-ADP-4) |
| The schema | `prism-gateway migrate` is run before the new code is deployed. A host refuses to start against a schema version it does not support, with an error that names the command (GW-STO-3) |
| Rolling upgrade (GW-STO-4) | Instances of two consecutive minor versions run against one database. A migration of a minor release only adds; a removal comes one minor release after the code stopped using what is removed. Usage records carry a format version, and a reader ignores fields it does not know |
| Configuration | A key that is renamed keeps working under its old name for the deprecation period, with a warning at start-up that names the new key |
| Rollback | The previous minor version runs on the migrated schema, by the same rule. A migration is never reversed in place |
| One process, several products | They are upgraded together, since they share one registration of the gateway |

## 11. Performance, reliability and scalability

**Budgets.** The measures are defined in [02](02-call-pipeline.md), section 13 and [04](04-usage-cost-and-quotas.md), section 13, and tested as [10](10-test-strategy-and-conformance.md), section 8 specifies.

| Requirement | Budget | Where it is spent |
|---|---|---|
| GW-NFR-PERF-1 | At most 2 ms of overhead for a chat call at the 95th percentile, with the in-memory store | Resolution, the per-request decorators, metering |
| GW-NFR-PERF-2 | A streamed update leaves within 1 ms of its arrival at the 95th percentile | Every decorator forwards before it does anything else |
| GW-NFR-PERF-3 | 1,000 concurrent calls waiting on providers in one process, with no blocked thread | Asynchronous from end to end; no limit on pooled connections |
| GW-NFR-PERF-4 | Recording usage adds at most 1 ms to a call at the 95th percentile, with PostgreSQL | The call only queues a record; the write is behind the channel |

**Reliability.**

| Requirement | Design |
|---|---|
| GW-NFR-REL-1 | An optional component that fails does not fail a call. A telemetry exporter is the host's and is never awaited. A usage sink has its own queue and task. The audit sink is awaited only for management operations, never in a model call. A failed quota warning is logged and dropped |
| GW-NFR-REL-2 | Every network call has a timeout by default: an attempt (120 s) and all attempts (180 s); a connect (10 s); a connection check (10 s); a store command (the store's `CommandTimeout`); a read of quota counters (2 s); a read of a secret (5 s) |
| GW-NFR-REL-3 | Section 9, and [04](04-usage-cost-and-quotas.md), section 5 |
| What is not optional | The tenant's settings, the policy and the quota. When one cannot be evaluated the call is refused (GW-SEC-9), because serving it would bypass a control |

**Fairness (GW-NFR-SCL-2).** A tenant that runs at its limits adds no more than 10% to the overhead of another tenant's call at the 95th percentile.

| Shared resource | How one tenant is kept from the others |
|---|---|
| Rate-limit buckets | One set for each tenant and connection. A tenant that waits does so in its own queue |
| The usage channel | One channel, bounded. A tenant that floods it can cause drops; the flush takes records of all tenants in arrival order, and the drop is counted by tenant so that it is seen |
| The flush | Appends of different tenants run side by side (`FlushConcurrency`), so one tenant's slow append does not hold another's |
| Locks | The client cache and the settings cache lock for a key, never globally |
| The thread pool | Nothing blocks. A tenant's waiting calls hold timers and continuations, not threads |

## 12. Documentation

Documentation covers a quick start, a guide for each area of section 7 of the requirements, a full API reference and an operations guide (GW-DX-2, verified by review).

| Part | Content | Kept current by |
|---|---|---|
| Quick start | The ten lines of [01](01-solution-structure-and-contracts.md), section 5, for each provider | The sample is compiled and run by the pipeline with the scripted model |
| Guides | Asking for a model; connections and credentials; the catalogue; resilience; usage, cost and quotas; tenancy; security; storage; observability; testing; serving over HTTP; writing a provider; writing a store adapter | Code blocks marked as compiled are compiled |
| Reference | The public API from documentation comments; the error codes; the configuration keys; the metrics and spans; the log events; the permissions and audit actions | Generated from the code and compared by a gate |
| Operations guide | Deployment shapes, migration and upgrade, rotation of a credential, changing prices, reading usage, quotas and warnings, what each health status means, the limits of per-process rate limiting | Reviewed at each release |
