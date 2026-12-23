# Prism Gateway — System Architecture

> **Revised 2026-12-23:** section 9 corrected to the versions the built component pins, and the test tools it does not use removed ([implementation/STATUS.md](../implementation/STATUS.md), section 4).

| | |
|---|---|
| Status | Draft 0.1 |
| Date | 2026-12-23 |
| Scope | Version 1.0 of the component |
| Requirements | [System requirements](../requirements/system-requirements.md), draft 0.1 |
| Design | [Low-level design](../design/README.md), draft 0.1 |

This document is the system view of Prism Gateway: what it is, where it sits, what it is made of, how a call passes through it, where it keeps data, how it is deployed, and what it is built on. The [low-level design](../design/README.md) specifies each part. Nothing described here is built: version 1.0 is to be extracted from the model gateway of Prism-RAG ([design 08](../design/08-extraction-and-adoption.md)).

## 1. What it is

Prism Gateway is the one path from a Prism product to a language model. A product asks it for a model and receives a ready client: an `IChatClient` or an `IEmbeddingGenerator` of `Microsoft.Extensions.AI`. Between that client and the provider, the gateway supplies what every product needs and none should build twice.

| It provides | In short |
|---|---|
| Provider access | Anthropic, OpenAI, endpoints that speak OpenAI's protocol, and Ollama, each as a package. A third party can add one |
| Connections and credentials | A deployment's connections, a tenant's own credentials, and connections that a host supplies |
| A catalogue | What each model is and can do, checked before a provider is called |
| Resilience | Retry at one level, fallback over a route, timeouts, a deadline, rate limits with two lanes |
| Accounting | One usage record for each call, cost from a price table, one ledger for the deployment, quotas for each tenant |
| Tenancy and policy | The tenant in every request, settings that only narrow, isolation in the process and in the database |
| Evidence | Traces, metrics, logs, audited management operations |

| It does not provide | Who does |
|---|---|
| The agent loop, tool calling and its policy, guardrails, approvals | Prism-Agents |
| Retrieval, ingestion, prompt templates | Prism-RAG |
| Durable workflows | Prism AI Workflow |
| A user interface, invoicing, a cache of responses, training or hosting of models | Out of scope |

It is a set of .NET libraries that a product embeds. A deployment gains no new service (decision G2). An HTTP form is an optional package.

## 2. Context

![Prism Gateway in its setting: a set of libraries inside one host process, asked for models by Prism-RAG, Prism-Agents, Prism AI Workflow and the host's own code; it reaches Anthropic, OpenAI and compatible endpoints and Ollama through provider packages, keeps its ledger in the schema prism_gateway of PostgreSQL, is given a secret provider, an authorizer, an endpoint guard, a redactor, an audit sink and a connection source by the host, and emits telemetry that an optional backend can receive.](images/prism-gateway-context.svg)

*Figure 1. Prism Gateway in its setting.*

| Neighbour | Relation |
|---|---|
| Prism-Agents | Obtains a chat client for each step of a run, with the run, the session, the agent and the step as tags, the run's remaining time as the deadline and the agent's fallback models. It keeps what belongs to a run above the client |
| Prism-RAG | Obtains chat, embedding and reranking models. Its ingestion uses the background lane. It supplies the provider instances of a workspace through `IConnectionSource` |
| Prism AI Workflow | The model node obtains its client from the gateway |
| The host | Composes the gateway, and fills its host interfaces: a secret provider, an authoriser, an endpoint guard, a redactor, an audit sink |
| Providers | Reached over TLS with the credential of the tenant that calls |
| PostgreSQL | Holds the ledger, the quota counters and tenants' settings, in the schema `prism_gateway`, in the database the other products use |
| An operator | Configures connections, prices and quotas; reads usage; runs the migrations with the `prism-gateway` tool |

Dependencies point down. The three products depend on the gateway, and the gateway depends on none of them, nor on Microsoft Agent Framework (decision G3). That is what lets all three share it.

## 3. Drivers

| Driver | Consequence in the architecture |
|---|---|
| One owner for model access in the suite (decision G1) | No product makes a provider's client. An architecture rule in each product enforces it |
| Three consumers with different stacks | Built on `Microsoft.Extensions.AI` alone, returning that library's own client, which an agent, a workflow node and plain code all accept |
| No new service | A library with in-memory stores by default. PostgreSQL is the only service it may need, and no store at all is a supported mode |
| Many tenants in one process | The tenant is an argument of every request and of every store operation. Nothing is read from an ambient place, and nothing that holds a credential is shared |
| A call must not wait for accounting | Usage goes through a bounded recorder behind the call. The caller receives its usage with the response either way |
| One level of retry | Retry is a decorator of the gateway, provider SDKs do not retry, and a consumer is told whether a retry can succeed |
| Extraction, not a rewrite (decision G8) | The pipeline and the provider packages keep the shape they have in Prism-RAG. What is new sits around them |

## 4. Layers

![Layers of Prism Gateway: on top what a consumer keeps, its own decorators and its unit of work; then what Prism Gateway adds, the request API and catalogue, the chat, embedding and reranking pipelines, usage, cost and quotas, tenancy and policy, and shared services; then what Microsoft.Extensions.AI supplies, the model interfaces, their options and content types and the OpenTelemetry clients; and at the bottom the ports, each with the adapters that ship for it.](images/prism-gateway-layers.svg)

*Figure 2. The layers: what a consumer keeps, what Prism Gateway adds, and what `Microsoft.Extensions.AI` supplies.*

| Layer | Holds | Design |
|---|---|---|
| The consumer | Its own decorators and its unit of work: a run's budget, a step journal, the tool loop | [08](../design/08-extraction-and-adoption.md) |
| The request API and the catalogue | `IModelGateway`, `ModelRequest`, `IModelCatalogue`, routes and defaults, capability checks | [01](../design/01-solution-structure-and-contracts.md), [03](../design/03-providers-and-catalogue.md) |
| The pipelines | Chat, embedding and reranking, each a stack of decorators | [02](../design/02-call-pipeline.md) |
| Usage, cost and quotas | Metering, the price table, the recorder, the ledger, quotas | [04](../design/04-usage-cost-and-quotas.md) |
| Tenancy and policy | Tenant settings, the narrowing rule, authorisation, secrets, the endpoint guard, redaction, audit | [06](../design/06-tenancy-and-security.md) |
| Shared services | The client cache, the transport, token counters, telemetry, health checks | [03](../design/03-providers-and-catalogue.md), [07](../design/07-hosting-observability-and-operations.md) |
| Providers and stores | Packages behind interfaces, each proved by a conformance suite | [03](../design/03-providers-and-catalogue.md), [05](../design/05-data-design.md), [10](../design/10-test-strategy-and-conformance.md) |
| `Microsoft.Extensions.AI` | The model interfaces, their options and content types, and the telemetry decorators | — |

## 5. Packages

![The packages of Prism Gateway and the direction of their dependencies: the three Prism products reference the two core packages; a host application names the provider and store packages it wants; those packages, and the testing, conformance, command-line, server and tokenizer packages, reference the core; the core references Microsoft.Extensions.AI and nothing else.](images/prism-gateway-packages.svg)

*Figure 3. The packages and the direction of their dependencies.*

| Package | Role | In 1.0 |
|---|---|---|
| `PrismAI.Gateway.Abstractions` | Every interface and record, and the error model | Must |
| `PrismAI.Gateway` | The engine: pipelines, catalogue, client cache, recorder, quotas, in-memory stores | Must |
| `PrismAI.Gateway.Providers.Anthropic`, `.OpenAI`, `.Ollama` | The three providers | Must |
| `PrismAI.Gateway.Stores.PostgreSql` | The durable stores and their migrations | Must |
| `PrismAI.Gateway.Testing`, `PrismAI.Gateway.Conformance` | The scripted model and test doubles; the five suites | Must |
| `PrismAI.Gateway.Cli` | The `prism-gateway` tool | Should |
| `PrismAI.Gateway.Server` | Chat and embeddings over HTTP, and the management routes | Should |
| `PrismAI.Gateway.Tokenizers` | Exact token counters | Should |

A product references the two core packages. A host's composition root names the providers and the store it wants. The dependency rules, and the architecture tests that enforce them, are in [design 01](../design/01-solution-structure-and-contracts.md), section 3.

## 6. Anatomy of a call

![Anatomy of a call through Prism Gateway in three parts. Resolve: the target becomes a route, each model a connection and a descriptor, the tenant's policy and the required capabilities are checked, the credential is fetched and the cached pipeline is found or built. Call: the request passes the nine decorators of the chat pipeline to the provider, and each streamed update flows straight back. Account: a usage record goes through the recorder into the ledger with the quota counters, and the usage of the call returns to the caller with the response. A refusal can happen at resolution, at the quota or at a rate limit, before any provider is called.](images/prism-gateway-call.svg)

*Figure 4. Anatomy of a call: resolve, call, account.*

| Phase | What happens | Design |
|---|---|---|
| Resolve | The target becomes a route. Each model gets its connection and its descriptor. The tenant's policy and the required capabilities are checked. The cached pipeline is found, or built with the tenant's credential. A request that cannot be served is refused here, before any provider is called | [03](../design/03-providers-and-catalogue.md), section 3 |
| Call | The request passes the decorators: quota, fallback, usage metering, retry, redaction, telemetry, model metadata, rate limiting, and the provider's client. A streamed update is forwarded as it arrives | [02](../design/02-call-pipeline.md) |
| Account | One usage record for each model that was tried, with its cost. The caller receives `ModelCallUsage` with the response. The record goes to the ledger through a bounded recorder, where it also increments the tenant's quota counters | [04](../design/04-usage-cost-and-quotas.md) |

Three properties hold for every call. The gateway does not loop and invokes no tool: one call in is at most one answer out. A failure is retried at one level only, within the deadline that the caller gave. Recording usage never fails a call.

## 7. Data, tenancy and trust

![Trust boundaries of Prism Gateway and the control on each: a consumer names the tenant in every request; inside the host process every client, cache entry, rate-limit bucket and counter is held for one tenant; a call to a provider carries the tenant's credential over TLS, and a tenant's own endpoint passes the endpoint guard; PostgreSQL enforces the tenant with row-level security under a role that cannot change the schema; telemetry carries no content unless two switches are on; and a management caller needs a named permission and is audited.](images/prism-gateway-trust-boundaries.svg)

*Figure 5. Trust boundaries and the control on each.*

| Boundary | Control |
|---|---|
| A consumer and the gateway | The consumer names the tenant in every request. The gateway trusts its consumer, which is code of the same process, and does not authenticate it. Management operations take the caller and check a permission |
| Tenants within the process | Every client, cache entry, rate-limit bucket and counter is held for one tenant |
| The process and a provider | TLS by default. The credential of the tenant that calls. A tenant's own endpoint passes the host's endpoint guard, and is refused where no guard is registered. Content is redacted where a redactor is registered |
| The process and PostgreSQL | A role that cannot change the schema. A session setting for the tenant in each transaction. Row-level security, forced, on every tenant-owned table |
| The process and telemetry | No content unless the operator and the tenant both turned it on. Never a credential |

| What is kept | Where | Holds content |
|---|---|---|
| Usage records and their daily sums | `usage_records`, `usage_daily` | No prompt and no response |
| Quota limits and counters | `quotas`, `quota_usage` | No |
| Tenants' settings, every version | `tenant_settings` | References to secrets, never values |
| Credentials | The host's secret provider | Not in the gateway's store |
| The audit trail | The deployment's, through `IGatewayAuditSink` | Not in the gateway's store |

The tenancy model, the layers of isolation and the threat model are in [design 06](../design/06-tenancy-and-security.md). The schema is in [design 05](../design/05-data-design.md).

## 8. Deployment

![Four deployment shapes of Prism Gateway: embedded in one product, with in-memory stores or none; one process that holds several Prism products with one registration of the gateway and PostgreSQL, which is the suite's Minimal profile; several processes that share one ledger in PostgreSQL; and, as an option, a host of its own that serves chat and embeddings over HTTP in OpenAI's form.](images/prism-gateway-deployment.svg)

*Figure 6. Four deployment shapes.*

| Shape | Stores | Suits |
|---|---|---|
| Embedded in one product | In memory, or none | A developer's machine, a test, a single-user tool |
| One process with several products | PostgreSQL | The suite's Minimal profile: one registration, one set of connections, one ledger |
| Several processes, one ledger | PostgreSQL, shared | A scaled-out deployment. Quotas hold across instances; rate limits are kept in each process |
| A host of its own, as an option | PostgreSQL | Callers that are not .NET code; one point of egress |

Upgrade, the configuration reference, health checks and the command-line tool are in [design 07](../design/07-hosting-observability-and-operations.md).

## 9. Technology stack

Versions are those that the Prism AI suite pins on 2026-12-22. A suite release names one version of each for all its products.

| Concern | Choice | Version | Used by |
|---|---|---|---|
| Runtime | .NET | 10 (SDK 10.0.400, with `rollForward: latestPatch`) | Everything |
| Model abstractions | `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions` | 11.0.1 | The core |
| Hosting | `Microsoft.Extensions.Hosting.Abstractions`, `.Options`, `.Logging.Abstractions`, `.Diagnostics.HealthChecks.Abstractions` | 11.0.0: `Microsoft.Extensions.AI` 11.0.1 requires the 11.0 line. `System.Text.Json` and `Microsoft.Bcl.Cryptography` are pinned to 11.0.1, because 11.0.0 has two high advisories (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89) | The core |
| Anthropic | `Anthropic` | 13.13.0 | The Anthropic provider |
| OpenAI | `OpenAI`, `Microsoft.Extensions.AI.OpenAI` | 2.15.0, 11.0.1 | The OpenAI provider |
| Ollama | `OllamaSharp` | 5.5.2 | The Ollama provider |
| Database driver | `Npgsql` | 10.0.4 | The PostgreSQL stores |
| Database | PostgreSQL | 15 to 18 | The PostgreSQL stores |
| Tokenizers | `Microsoft.ML.Tokenizers` | 3.0.0 | The tokenizers package |
| Web | ASP.NET Core; `Microsoft.AspNetCore.Authentication.JwtBearer` and `Microsoft.AspNetCore.TestHost` | 10; 10.0.15 (no 11.0 exists) | The server package, the reference host and its tests |
| Telemetry | `System.Diagnostics` activity source and meter; OpenTelemetry semantic conventions for generative AI | — | The core. No OpenTelemetry package is referenced by the core |
| Tests | `xunit.v3` 4.0.3, `AwesomeAssertions` 9.6.0, `NSubstitute` 6.2.0, `Verify` 33.7.2, `CsCheck` 5.0.1, `Testcontainers` 4.17.0, `BenchmarkDotNet` 0.15.8. The scripted provider endpoint is the conformance package's own `HttpMessageHandler`, and the architecture rules use reflection and source inspection, so neither WireMock.Net nor NetArchTest is used | as listed | Test projects |

Not used, on purpose: Microsoft Agent Framework, an object-relational mapper, an HTTP resilience library, a message broker, a distributed cache. The core depends on stable releases only (GW-PLT-4).

## 10. Quality attributes

| Attribute | Target | How the architecture meets it |
|---|---|---|
| Overhead | At most 2 ms for a chat call, and 1 ms for a streamed update, at the 95th percentile | Cached pipelines; a thin client for each request; decorators that forward before they do anything else |
| Concurrency | 1,000 calls waiting on providers in one process | Asynchronous from end to end; no limit on pooled connections |
| Reliability | A failing exporter, sink or ledger fails no call. A crash loses at most two seconds of usage records | The recorder; best-effort sinks; every network call has a timeout |
| Isolation | No tenant reads or affects another | The tenant in every key and every store operation; row-level security; a suite that attacks it |
| Security | No credential or content where it does not belong | Secrets fetched when needed and kept for a bounded time; content capture needs two consents; failing closed |
| Scalability | Instances share nothing in memory that an answer depends on | Quotas through the store; rate limits stated as per process |
| Evolvability | A provider or a store can be added without changing the core | Interfaces, with a conformance suite for each |
| Portability | Windows, Linux, macOS, and a Linux container | No native dependency in the core |

The numbers are the requirements' proposals. The tests and the reference deployment that measure them are in [design 10](../design/10-test-strategy-and-conformance.md), section 8.

## 11. Decisions

The decision records are in [design 09](../design/09-architecture-decision-records.md). G1 was taken by the owner. The others are proposals.

| Decision | Record |
|---|---|
| A component of its own, beneath the three products | ADR-001 |
| A library first; an HTTP form is optional | ADR-002 |
| Built on `Microsoft.Extensions.AI` alone | ADR-003 |
| Version 1.0 is extracted from Prism-RAG's gateway | ADR-005 |
| The tenant is a string in every request | ADR-006 |
| A thin client for each request, over cached parts | ADR-007 |
| Retry in a decorator, at one level | ADR-008 |
| Fallback over a route, and never for embeddings | ADR-009 |
| Usage through a buffered recorder into one ledger | ADR-010 |
| Quotas at admission, from shared counters of bounded age | ADR-011 |
| Rate limits are kept in each process | ADR-012 |
| The PostgreSQL driver directly, in a schema of its own | ADR-013 |
| Host interfaces of its own, in the shapes Prism-Agents uses | ADR-014 |
| The gateway invokes no tools | ADR-020 |

## 12. Risks and open questions

| Risk | Consequence | Response |
|---|---|---|
| The gateway is a release that three products wait for | A slip or a defect holds all three | A small public surface; the abstractions and the testing package first, so that consumers can compile and test early |
| Extraction meets more coupling than was read | Parts marked as moved are rewritten | A spike for each part, and an extraction record that is reviewed |
| Rate limits are per process | A tenant can exceed its configured rate by the number of instances | Stated in the documentation; a shared limiter is a later option (open question 5) |
| Up to two seconds of usage records can be lost in a crash | A quota can be exceeded by what was lost | The bound is configurable; the alternative, a write before each call returns, is open question 4 |
| The suite's documents still describe three products | Readers find two owners for model access | [Design 08](../design/08-extraction-and-adoption.md), section 11 lists what has to change |

The seven open questions are in section 13 of the [requirements](../requirements/system-requirements.md). The ones that shape the architecture most are whether the gateway has a release of its own (1), where a tenant's connections live when Prism-RAG is the host (3), and whether the HTTP form is in version 1.0 (6).

## 13. References

- The [system requirements](../requirements/system-requirements.md) and the [low-level design](../design/README.md) of this component.
- The Prism AI suite: [strategic product architecture](../../docs/architecture/prism-suite-architecture.md) and [simplification plan](../../docs/design-changes/prism-suite-simplification-plan.md).
- Prism-Agents: [model access](../../Prism-Agents/design/05-model-gateway.md), the first consumer.
- The figures are generated by `tools/prism-gateway-figures.py`. Edit the script, not the SVG files.
