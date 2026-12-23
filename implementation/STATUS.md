# Implementation Status

**Date:** 2026-12-23 · Implementation under way: the code is in `src/`, the tests in `tests/`, the samples in `samples/`.

This file says where every work package of the [plan](README.md) stands. A work package is *Not started*, *In progress*, *In review* or *Done*. Whoever takes one sets its row. A deviation from the plan or from the design is logged in section 4, and the plan or the design is corrected in the same change.

## 1. Summary

| Phase | Work packages | Engineer-weeks | Not started | In progress | In review | Done |
|---|---|---|---|---|---|---|
| 0 Foundations and proofs | 7 | 5.5 | 1 | 1 | 0 | 5 |
| 1 Asking for a model | 13 | 14 | 0 | 0 | 2 | 11 |
| 2 Providers | 7 | 8 | 0 | 0 | 5 | 2 |
| 3 Usage, cost and quotas | 7 | 10.5 | 0 | 0 | 1 | 6 |
| 4 Tenancy and storage | 6 | 9.5 | 1 | 0 | 4 | 1 |
| 5 Security and management | 5 | 5.5 | 0 | 0 | 1 | 4 |
| 6 Observability, hosting and tooling | 8 | 9.5 | 1 | 0 | 3 | 4 |
| 7 Adoption and release | 8 | 9 | 6 | 0 | 2 | 0 |
| **Total** | **61** | **71.5** | **9** | **1** | **18** | **33** |

## 2. What must arrive from outside

| Name | What it is | State on 2026-12-23 |
|---|---|---|
| `RAG-1.0` | Prism-RAG 1.0 released: the code that is extracted, and the two kits frozen at that commit | Built, in review; not released |
| `AG-P1` | Prism-Agents has reached phase 1 of its own plan, so that there is a consumer to build and test | Specified, not built |
| `PW-NODE` | A release of Prism AI Workflow whose model node can take its client from a service | Its node makes its own client |

## 3. Work packages

### Phase 0 — Foundations and proofs

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 0.1 | Repository, solution and build files | S | — | Done |
| 0.2 | The pipeline and its gates | M | 0.1 | In progress |
| 0.3 | Abstractions: requests, errors, options and composition | M | 0.1 | Done |
| 0.4 | Architecture rules | S | 0.3 | Done |
| 0.5 | The probe of Microsoft.Extensions.AI | S | 0.1 | Done |
| 0.6 | The testing package, first slice | M | 0.3 | Done |
| 0.7 | Extraction spikes | M | 0.1, RAG-1.0 | Not started — waits for RAG-1.0 |

### Phase 1 — Asking for a model

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 1.1 | The provider interface, connections and their sources | M | 0.3 | Done |
| 1.2 | The catalogue and descriptors | M | 1.1 | Done |
| 1.3 | Routes, defaults and resolution | M | 1.2 | Done |
| 1.4 | The client cache and the transport | L | 1.3 | In review |
| 1.5 | The chat pipeline: order, context and streaming | L | 1.4, 0.7 | In review |
| 1.6 | Parameters | S | 1.5 | Done |
| 1.7 | Capability checks | S | 1.5 | Done |
| 1.8 | Retry and timeouts | L | 1.5 | Done |
| 1.9 | Fallback and the deadline | M | 1.8 | Done |
| 1.10 | Rate limiting and lanes | M | 1.5 | Done |
| 1.11 | The embedding pipeline | M | 1.8, 1.10 | Done |
| 1.12 | Reranking | S | 1.8 | Done |
| 1.13 | Token counting | S | 1.2 | Done |

### Phase 2 — Providers

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 2.1 | The conformance package and the chat suite | L | 1.5, 1.8 | Done |
| 2.2 | The embedding and reranking suites | M | 2.1, 1.11, 1.12 | In review |
| 2.3 | The Anthropic provider | M | 2.1, 0.7 | In review |
| 2.4 | The OpenAI provider and compatible endpoints | L | 2.2, 0.7 | In review |
| 2.5 | The Ollama provider | M | 2.2, 0.7 | In review |
| 2.6 | The connection check | S | 2.3 | Done |
| 2.7 | A third party's provider | S | 2.1 | In review |

### Phase 3 — Usage, cost and quotas

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 3.1 | The usage record and metering | L | 1.5, 1.9, 1.11 | Done |
| 3.2 | Prices and cost | M | 3.1 | Done |
| 3.3 | The recorder | L | 3.1 | In review |
| 3.4 | Store interfaces and the in-memory stores | L | 3.3 | Done |
| 3.5 | Reading usage, and sinks | M | 3.4 | Done |
| 3.6 | Quotas and warnings | L | 3.4 | Done |
| 3.7 | With no store | S | 3.5, 3.6 | Done |

### Phase 4 — Tenancy and storage

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 4.1 | Tenants and their settings | L | 3.4 | Done |
| 4.2 | The PostgreSQL schema, migrations and roles | L | 3.4 | In review |
| 4.3 | The PostgreSQL stores | XL | 4.2 | In review |
| 4.4 | The tenant isolation suite | M | 4.3, 4.1 | In review |
| 4.5 | Retention, forgetting, deletion and export | M | 4.3 | In review |
| 4.6 | Rolling upgrade | S | 4.3 | Not started |

### Phase 5 — Security and management

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 5.1 | Secrets and the endpoint guard | M | 1.4, 4.1 | Done |
| 5.2 | Redaction and content capture | M | 1.5, 4.1 | Done |
| 5.3 | Management operations and authorisation | L | 3.5, 4.5, 2.6 | Done |
| 5.4 | Audit | S | 5.3 | Done |
| 5.5 | Failing closed, and what leaves the deployment | M | 5.1, 5.3 | In review |

### Phase 6 — Observability, hosting and tooling

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 6.1 | Traces, metrics and logs | L | 3.1, 1.9, 1.10 | In review |
| 6.2 | Health checks | S | 4.3, 2.6 | Done |
| 6.3 | The command-line tool | M | 5.3, 4.2 | Done |
| 6.4 | The server package: model routes | L | 3.6, 5.2 | Done |
| 6.5 | The server package: management routes and the reference host | M | 6.4, 5.3 | In review |
| 6.6 | Record and replay | S | 0.6 | Done |
| 6.7 | Samples and the quick start | S | 2.3, 3.5 | In review |
| 6.8 | Documentation | L | all of the above | Not started |

### Phase 7 — Adoption and release

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 7.1 | Prism-Agents on the gateway | M | 3.1, 0.6, AG-P1 | In review |
| 7.2 | Prism-RAG's adapter and its source of connections | L | 5.3, RAG-1.0 | In review |
| 7.3 | Prism AI Workflow's model node | S | 3.1, PW-NODE | Not started — external (PW-NODE) |
| 7.4 | Performance on the reference deployment | L | 4.3, 6.4 | Not started |
| 7.5 | The conformance, version and platform matrices | M | 2.5, 4.4 | Not started |
| 7.6 | Parity and the extraction record | S | 0.7, 2.5, 6.1 | Not started — waits for WP-0.7 |
| 7.7 | The security review | M | 5.5, 4.4 | Not started |
| 7.8 | Release engineering and the release check | M | 0.2, all | Not started |

## 4. Deviations

Each entry: the date, the work package, what the plan or the design said, what was done instead and why. The plan and design documents themselves have not been edited yet; correcting them is an open item.

| Date | WP | The plan or design said | Done instead, and why |
|---|---|---|---|
| 2026-12-23 | 0.1 | `AnalysisLevel` latest-all | latest-recommended, with reasoned suppressions in `.editorconfig`. Latest-all floods the build with style rules that the design does not ask for |
| 2026-12-23 | 0.1 | One public type per file | Closely related types share a file (the error model, the store contracts, the options) |
| 2026-12-23 | 0.1 | Microsoft.Extensions.* 10.0.x (architecture §9) | 11.0.0: Microsoft.Extensions.AI 11.0.1 requires the 11.0 line. System.Text.Json pinned to 11.0.1, because 11.0.0 has two high advisories (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89). Microsoft.Bcl.Cryptography pinned to 11.0.1 for the same advisory. Microsoft.AspNetCore.TestHost and JwtBearer are 10.0.15, since no 11.0 exists |
| 2026-12-23 | 0.1 | SDK 10.0.400 | `global.json` pins 10.0.400 with `rollForward: latestPatch`; the machine has 10.0.405 |
| 2026-12-23 | 0.3 | Options validated by one validator per section, failures returned | One validator over every section. At start-up it throws `GatewayConfigurationException` with every error, so whichever service reads the options first reports them. A reload at run time is logged and never fails a call (design 01 §6), and the price table keeps the table in effect (design 04 §4) |
| 2026-12-23 | 0.3 | `ModelException.ProviderRequestId` and `Detail` init-only | Settable, so that the provider error map can stamp them on an exception it has made |
| 2026-12-23 | 0.4 | NetArchTest | Reflection and source inspection; NetArchTest is not needed for these rules |
| 2026-12-23 | 0.5 | Probe P3: the last update carries the response id and the message id of the update before | In Microsoft.Extensions.AI 11.0.1, an update with a message id puts its `AdditionalProperties` on the message. The gateway's usage update therefore carries the response id and no message id, so `GetGatewayUsage()` works on the assembled response. Recorded in `tests/Prism.Gateway.Probe/results/11.0.1/summary.txt`. Design 02 §3 needs this correction |
| 2026-12-23 | 1.5 | The span `prism.gateway.call` is made by `UsageMeteringChatClient` | Made by `QuotaChatClient`, the outermost per-request decorator, so that a call refused by a quota also has its call span (design 07 §2 asks for that) |
| 2026-12-23 | 1.8 | Retry retries whatever is `Retryable` | Retry retries only `ModelThrottledException`, `ModelTimeoutException` and `ModelUnavailableException`, as design 02 §5.1 lists. A gateway check (`gateway.unavailable`) or a quota says `Retryable` to the consumer, not to the retry decorator |
| 2026-12-23 | 2.1 | `ProviderErrorMap` and `ErrorMappingChatClientBase` in the conformance package | In the abstractions (`Prism.Gateway.Providers`): provider packages may reference only the abstractions and their SDK (document 00 §3.1). `FailedResponseObserver` was added there too, for SDKs that hide response headers (Anthropic, OllamaSharp) |
| 2026-12-23 | 2.1 | `ConformanceEndpoint` on WireMock.Net | An `HttpMessageHandler` given to the provider as its transport. It speaks the three wire protocols, sees every request, needs no socket, and proves that the transport is used |
| 2026-12-23 | 2.1 | The check of a cut-off stream in each provider package | In `ErrorMappingChatClientBase`, which every package derives. The suite found that the OpenAI SDK completes a truncated stream silently |
| 2026-12-23 | 2.3 | Temperature and seed reach the provider | The Anthropic SDK 13.13.0 has no temperature or seed parameter, and it signs requests with `Authorization: Bearer` rather than `x-api-key`. The chat suite's parameter case can be narrowed per provider (`ParametersOnTheWire`) |
| 2026-12-23 | 2.7 | The sample references published packages from the local feed | Project references, with the package reference shown in its README; `pack-local` exists but the feed is not wired |
| 2026-12-23 | 3.5 | `GatewayStoreMode` and the in-memory store are the library's default | Kept, per the owner's decision of 2026-12-23: PostgreSQL is the SQL backend and the default of every shipped host (reference host, CLI, samples, integration tests); the library keeps its in-memory stores as the fallback that needs no setup (GW-DX-1) |
| 2026-12-23 | 3.7 | With no store, the pipeline holds no quota decorator (plan) | `QuotaChatClient` is always present (design 02 §1 holds over the plan); with no store it checks no quota. `NoStoreModeTests` asserts that |
| 2026-12-23 | 4.2 | Six tables | A seventh, `schema_history`, keeps the checksum of each applied script so that a changed script stops the migrator |
| 2026-12-23 | 4.3 | Sums read `usage_daily` for days older than 24 hours | Sums read `usage_records` alone. The roll-up is filled and exported, but not yet read |
| 2026-12-23 | 5.2 | Captured content passes the redactor for `Telemetry` | A client captures content only when no redactor is registered, or when outbound redaction is on, so that what is captured is what was redacted. Otherwise it captures none, as design 06 §9 allows |
| 2026-12-23 | 6.1 | `AddPrismGatewayInstrumentation` on the OpenTelemetry builders | The core references no OpenTelemetry package, so a host adds `GatewayTelemetryNames.SourceName` with `AddSource` and `AddMeter` |
| 2026-12-23 | 6.3 | The tool's configuration | `--set key=value` overrides configuration. `migrate` reads `--connection` or `Prism:Gateway:Stores:PostgreSql:OwnerConnectionString`. `tenants export` writes `<folder>/<tenant>.zip`. `--to` is exclusive. The operator from `--as` goes into each audit record's details |
| 2026-12-23 | 6.4 | Error codes of the catalogue only | An unauthenticated request answers 401 with `gateway.unauthenticated`, which is not in the error catalogue. A stream limit per caller answers 429 `model.rate_limited`. A failure after the first streamed update is sent as a final SSE error event |
| 2026-12-23 | 6.5 | Export streams with bounded memory | The server builds the ZIP in memory before sending it |
| 2026-12-23 | 6.4 | `/v1/models` lists every connection of the tenant | It lists the connections in configuration and the registered default connections; a host connection source's connections are not listed |

**Open items of the work packages in review.**

| WP | Open |
|---|---|
| 0.2 | No pipeline definition yet; no Pester tests; `api-baseline`, `mutation`, `test-parity`, `bench` and `release-check` are stubs in `build.ps1`; the coverage gate collects coverage but applies no threshold |
| 1.4 | `RequestCostBenchmark` (Perf tier) |
| 1.5 | The case "runs in an Agent Framework agent": the gateway's tests do not reference Agent Framework |
| 2.2 | The nightly conformance matrix |
| 2.3, 2.4, 2.5 | `ExtractionParityTests` wait for the frozen kits of WP-0.7; the Ollama suites against a container with the reference models (nightly) |
| 2.7 | Build against packages from the local feed |
| 3.3 | `UsageRecordingBenchmark` |
| 4.2 | The matrix of PostgreSQL 15 to 18; the integration tests run on 17 |
| 4.3 | Sums from the roll-up; `StoreTimeBudgetTests` and the benchmark |
| 4.4 | The generated layer report |
| 4.5 | Dropping a whole month as a partition; a scheduled retention service (the CLI's `usage purge` runs it) |
| 5.5 | `TimeoutCoverageTests`; the two inventories generated into the documentation |
| 6.1 | Log scopes with the tenant and the trace; committed snapshots of the span tree |
| 6.5 | The OpenAPI document and its gate; the image build and `ReferenceHostImageTests` |
| 6.7 | The samples `MultiTenant`, `UsageReport` and `OverHttp` |
| 7.1 | The downstream job that builds Prism-Agents against the packages |
| 7.2 | The adapter in Prism-RAG (its own plan) |

## 5. Requirements that slipped

None yet. A Should that moves to a later 1.x release is listed here with its reason, as release criterion 1 of the requirements asks.
