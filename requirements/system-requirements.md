# Prism Gateway System Requirements

| | |
|---|---|
| Status | Draft 0.1 |
| Date | 2026-12-22 |
| Scope | Version 1.0 of the component |

## 1. Purpose

Prism Gateway is the one path from a Prism product to a language model. A product asks it for a model and receives a ready client. Between that client and the provider, the gateway supplies what every product needs and none should build twice: provider access, a tenant's own credentials, capability checks, retry and fallback, rate limits, usage, cost and quotas.

It is a set of .NET libraries built on `Microsoft.Extensions.AI`, which supplies the model interfaces. A product embeds it. A deployment gains no new service.

Before this document, model access had three homes in the Prism AI suite. Prism-RAG has a model gateway that is built. Prism-Agents specified one, to be extracted from Prism-RAG's. Prism AI Workflow has a model node with pricing of its own. The owner decided on 2026-12-22 that model access is a component of its own, which every Prism product uses (decision G1). The [suite architecture](../../docs/architecture/prism-suite-architecture.md) names one owner for every concern, and this component is now the owner of model access, usage and cost.

Version 1.0 is not written from nothing. It is extracted from the model gateway that Prism-RAG already has (decision G8).

## 2. Decisions

G1 was taken by the owner on 2026-12-22. The others are positions that this document proposes, so that the requirements can be reviewed as a whole. Section 13 lists the questions that stay open.

| # | Decision | Status | Where it shows |
|---|---|---|---|
| G1 | Model access is a component of its own, Prism Gateway. Every Prism product reaches models through it, and no other product builds a model gateway. | Taken | Throughout; section 7.14 |
| G2 | It is a set of .NET libraries that a product embeds. A deployment gains no new service. A host that serves it over HTTP is optional. | Proposed | Sections 7.12 and 7.13 |
| G3 | It is built on `Microsoft.Extensions.AI` and uses its abstractions. It depends neither on Microsoft Agent Framework nor on any Prism product, so that all three products can depend on it. | Proposed | Section 6 |
| G4 | Version 1.0 governs chat models and embedding models. Reranking is expected in 1.0. Speech and document recognition stay in Prism-RAG until a later version. | Proposed | GW-API-1, GW-PRV-9, GW-PRV-11 |
| G5 | Version 1.0 supports Anthropic, OpenAI, endpoints that speak OpenAI's protocol, and Ollama for local models. | Proposed | GW-PRV-1 |
| G6 | It is multi-tenant by design, with the tenant of the suite contract. | Proposed | Section 7.7 |
| G7 | The usage and cost of every model call in a deployment are recorded in one ledger, whichever product made the call. PostgreSQL is the default durable store, and nothing else is needed. | Proposed | Sections 7.5, 7.6 and 7.9 |
| G8 | Version 1.0 is built by extraction from Prism-RAG's model gateway, after Prism-RAG 1.0 has shipped. This document is the acceptance test for the extracted code. | Proposed | GW-PLT-9, GW-PLT-10 |
| G9 | The component is open source under the Apache License 2.0, and uses the names of the suite contract. | Proposed | GW-PLT-8; section 8.6 |

## 3. Terms

| Term | Meaning |
|---|---|
| Model | A language model served by a provider. A chat model answers messages. An embedding model turns text into vectors. A reranking model orders passages for a query. |
| Provider | A service or runtime that serves models: Anthropic, OpenAI, an Ollama server. |
| Connection | A provider, an endpoint, settings and a reference to a credential, under a name. |
| Model reference | A connection and a model name, written `connection/model`. |
| Route | A named, ordered list of model references. The first is used, and the others are fallbacks. |
| Client | What the gateway returns for a model: an `IChatClient` or an `IEmbeddingGenerator` of `Microsoft.Extensions.AI`. |
| Use | What a caller states when it asks for a client: the tenant, the feature the call serves, a lane, and tags. |
| Lane | Interactive or background. It decides whether a call that meets a rate limit fails fast or waits. |
| Tag | A correlation value that the caller attaches to its calls: a run, a session, a user, a resource. |
| Usage record | The record of one model call: who made it, with which model, how many tokens, at what cost, with what outcome. |
| Ledger | The store of usage records of a deployment. |
| Price table | The prices of models, which the operator keeps, from which cost is derived. |
| Quota | A limit on a tenant's tokens or cost in a period. |
| Tenant | An organisation or other isolated customer of the host. In the Prism AI suite it is a Prism-RAG workspace. |
| Host | The application that embeds the gateway. |
| Consumer | The code that asks the gateway for a model: Prism-Agents, Prism-RAG, Prism AI Workflow, or the host's own code. |

## 4. Users

| User | What they need from the gateway |
|---|---|
| Product developer | Obtain a model client in one call, with policy, resilience and accounting already applied. |
| Provider author | Add a provider as a package, and prove it with a published suite. |
| Operator | Configure connections and prices, cap spend, see usage and cost, rotate credentials. |
| Tenant administrator | Bring the tenant's own credentials, choose its models, read its usage. |
| Security reviewer | See where credentials are held, what leaves the deployment, and what is recorded. |

## 5. Conventions

Each requirement has an identifier and a priority:

- **Must**: required for version 1.0.
- **Should**: expected in 1.0, and may slip to a later 1.x release with a recorded reason.
- **Could**: wanted, and not planned for 1.0.

Identifiers are stable. A requirement keeps its identifier when its wording changes, and the identifier of a removed requirement is not reused. Every identifier starts with `GW-`, so that it cannot be mistaken for a requirement of another Prism product.

Every requirement is verified by an automated test unless it says otherwise. Numeric targets in section 8 are proposals to confirm against a prototype.

## 6. Platform

| ID | Requirement | Priority |
|---|---|---|
| GW-PLT-1 | A model obtained from the gateway is an `IChatClient` or an `IEmbeddingGenerator<string, Embedding<float>>` of `Microsoft.Extensions.AI`. It can be used wherever those are accepted: in an Agent Framework agent, in a workflow node, and in application code. | Must |
| GW-PLT-2 | Where `Microsoft.Extensions.AI` defines an abstraction, the gateway uses it and defines no parallel one. Verified by an architecture test. | Must |
| GW-PLT-3 | The core packages depend on `Microsoft.Extensions.AI` and the .NET hosting abstractions, and on no provider SDK, database driver, web framework, Agent Framework package or Prism product. | Must |
| GW-PLT-4 | Core packages depend only on stable releases. A feature that needs a preview package, or a type that is marked experimental, ships in a separate package that is marked as a preview. | Must |
| GW-PLT-5 | Each release states the range of `Microsoft.Extensions.AI` versions it supports, and is tested against the lowest and the highest version in that range. | Must |
| GW-PLT-6 | The gateway integrates with the .NET generic host: services are registered through dependency injection, settings are bound from .NET configuration and validated as options, and logs go through `ILogger`. | Must |
| GW-PLT-7 | Every operation that performs I/O is asynchronous and accepts a cancellation token. | Must |
| GW-PLT-8 | The gateway uses the names of the Prism AI suite contract: the service name `prism-gateway`, the attributes `prism.tenant.id`, `prism.run.id` and `prism.session.id`, metric names that start with `prism.gateway.`, and configuration keys under `Prism:Gateway:`. | Must |
| GW-PLT-9 | Version 1.0 starts from the code of Prism-RAG's model gateway as released in Prism-RAG 1.0: the pipeline's decorators, the provider plugins, usage metering, rate limiting, token counting, the test doubles and the conformance kits. A part is rewritten only when moving it is shown to cost more, and the reason is recorded. Verified by review. | Must |
| GW-PLT-10 | Each extracted part passes the conformance kit that it passed in Prism-RAG. | Must |
| GW-PLT-11 | A probe project compiles and runs against the pinned version of `Microsoft.Extensions.AI`, and fails the build when a type or a behaviour that the gateway relies on has changed. | Should |
| GW-PLT-12 | One process can host several Prism products that share the gateway: there is one registration, one set of connections and one ledger. | Must |

The table shows where each capability comes from.

| Area | `Microsoft.Extensions.AI` supplies | Prism Gateway adds | The consumer keeps |
|---|---|---|---|
| Model interfaces | `IChatClient`, `IEmbeddingGenerator`, their options and content types | Nothing | — |
| Providers | Nothing | Provider packages, connections, error mapping | — |
| Capabilities | Nothing | A descriptor for each model, and the check before a call | The check when its own configuration is built |
| Resilience | Nothing in a stable release | Retry, fallback, timeouts, rate limits | Limits on its own unit of work, such as a run |
| Usage and cost | Token counts on a response | The usage record, the price table, the ledger, quotas | Its own totals, such as a run's |
| Telemetry | Instrumentation for model calls | Tenant and tag attributes, cost metrics | — |
| Tool calling | The function-invoking client | Nothing: the gateway passes tool declarations and calls through | The tool loop, and its policy |

## 7. Functional requirements

### 7.1 Obtaining a model

| ID | Requirement | Priority |
|---|---|---|
| GW-API-1 | One service resolves a model reference, or a route, to a ready client: a chat client or an embedding generator. | Must |
| GW-API-2 | Every request for a client states the tenant and the feature that the call serves. It may carry tags: a run, a session, a user, an agent, a resource. The gateway attributes usage, telemetry and policy by them. | Must |
| GW-API-3 | A request can name a lane, interactive or background. The default is interactive. | Must |
| GW-API-4 | Asking for a client is cheap enough to do for every call. The gateway caches what is expensive to make, such as a provider's client, and a consumer need not. | Must |
| GW-API-5 | Model parameters are passed through the options of `Microsoft.Extensions.AI`: temperature, nucleus sampling, the output limit, stop sequences, a seed, a reasoning effort, and options that one provider alone reads. A default can be set for a connection or a model, and a caller's value wins. | Must |
| GW-API-6 | A streamed response is forwarded update by update as it arrives. No layer of the gateway buffers a response. | Must |
| GW-API-7 | A consumer can put decorators of its own around a client that the gateway returned. They sit outside the gateway's pipeline, and the gateway documents what they can rely on. | Must |
| GW-API-8 | A request can carry a deadline. No retry, no wait for a rate limit and no fallback goes beyond it. | Must |
| GW-API-9 | The gateway returns to the caller, with each response, the usage and cost it recorded for the call, the model that answered, and the number of attempts. | Must |
| GW-API-10 | A route can be defined for the deployment or for a tenant, and a request can name a route in place of a model reference. A request can also carry its own ordered list of fallback models. | Should |
| GW-API-11 | A default model can be set for each kind of model, for the deployment and for a tenant, and a request can ask for the default. | Should |

### 7.2 Providers and connections

| ID | Requirement | Priority |
|---|---|---|
| GW-PRV-1 | Version 1.0 supports Anthropic, OpenAI, endpoints that speak OpenAI's protocol, and Ollama. Ollama is the option for models that run locally. | Must |
| GW-PRV-2 | A third party can add a provider as a separate package, without changing the core. | Must |
| GW-PRV-3 | A connection is a provider, an endpoint, settings and a reference to a credential. A model reference names a connection, not a vendor. | Must |
| GW-PRV-4 | A connection is defined in the deployment's configuration, or for one tenant. A tenant can use a deployment's connection with a credential of its own. | Must |
| GW-PRV-5 | A host can supply connections, models and defaults from a source of its own, through an interface. Prism-RAG's provider instances of a workspace are the first such source. | Should |
| GW-PRV-6 | A provider package turns every failure into one of a documented set of errors with stable codes. Each states whether a retry can succeed. | Must |
| GW-PRV-7 | A provider package switches off the retries of its SDK. | Must |
| GW-PRV-8 | A connection can be checked on request: the endpoint is reached and the credential is accepted. | Should |
| GW-PRV-9 | Embedding models are supported for OpenAI, endpoints that speak OpenAI's protocol, and Ollama. The gateway batches the inputs of one request within the provider's limits. | Must |
| GW-PRV-10 | Each supported provider passes one conformance suite for each kind of model it offers (GW-EXT-4). For Ollama the suite runs against a named reference model. | Must |
| GW-PRV-11 | A reranking model can be obtained through the gateway, with usage recorded as for other models. | Should |

### 7.3 Catalogue and capabilities

| ID | Requirement | Priority |
|---|---|---|
| GW-CAT-1 | Each model has a descriptor: its kind, its capabilities (streaming, tool calling, parallel tool calls, structured output, image input, file input, reasoning, prompt caching), its context window, its output limit, the dimensions of its embeddings, and its tokenizer. | Must |
| GW-CAT-2 | A descriptor comes from a table that ships with the provider package, from the operator's configuration, or from the provider's own description of the model. The operator's configuration wins. A model with no descriptor is unknown, and is refused. | Must |
| GW-CAT-3 | A consumer can ask what a model can do before it uses it, so that a product can reject a configuration when that configuration is built. | Must |
| GW-CAT-4 | A request that needs a capability which the model does not declare is refused before a provider is called. | Must |
| GW-CAT-5 | The models of a connection can be listed. | Should |
| GW-CAT-6 | The gateway counts tokens for a model. The core ships an approximate counter, and says that it is approximate. Exact tokenizers are an optional package. | Should |

### 7.4 Resilience

| ID | Requirement | Priority |
|---|---|---|
| GW-RES-1 | The gateway retries transient provider failures (rate limits, timeouts and server errors) with exponential backoff and jitter, honours a provider's retry-after value, and makes the policy configurable. | Must |
| GW-RES-2 | Every call has a timeout by default, for one attempt and for all attempts together. | Must |
| GW-RES-3 | When a route or a request names fallback models, the next model is tried when the one before has failed after its retries with a failure that may pass. A fallback is never tried after the first update of a streamed response has been delivered, and never after a refused credential or an invalid request. | Should |
| GW-RES-4 | An embedding request never falls back to another model, because the vectors of two models cannot be compared. | Must |
| GW-RES-5 | Requests and tokens a minute can be limited for a tenant on a connection. A call in the interactive lane that would wait longer than a configurable time fails with an error that says when to retry. A call in the background lane waits. | Should |
| GW-RES-6 | A failure is retried at one level only, the gateway's. A provider's SDK does not retry (GW-PRV-7), and a consumer is told whether a retry can succeed. | Must |
| GW-RES-7 | A response that was cut off mid-stream is reported as a failure, and is not silently completed. | Must |
| GW-RES-8 | The gateway uses a provider's prompt caching where the model declares it, and reports the tokens that were read from and written to the cache. | Could |
| GW-RES-9 | A connection that keeps failing is rested for a time, and calls to it fail at once meanwhile. | Could |

### 7.5 Usage and cost

| ID | Requirement | Priority |
|---|---|---|
| GW-USE-1 | The gateway makes one usage record for each call that reached a provider. The record has the tenant, the kind of model, the connection, the provider and the model, the token counts that the provider reported (input, output, read from cache, written to cache, reasoning), the outcome, the number of attempts, the duration, the feature, the lane and the tags. | Must |
| GW-USE-2 | Cost is derived from a price table that the operator can edit without a restart. The currency is stated. A model without a price has an unknown cost, which is never shown or summed as zero. | Must |
| GW-USE-3 | A usage record states the version of the price table that its cost was derived from. | Must |
| GW-USE-4 | Usage records are kept in one ledger for the deployment, whichever product made the call (decision G7). | Must |
| GW-USE-5 | Recording usage never fails a call, and delays it by no more than a configurable bound. A record that could not be written is counted and reported. | Must |
| GW-USE-6 | A usage record holds no prompt and no response content. | Must |
| GW-USE-7 | Usage can be read by tenant, period, model, feature and tag, as records and as sums. | Should |
| GW-USE-8 | A host can receive every usage record through a sink that it registers. A sink that fails or is slow does not affect a call. | Should |
| GW-USE-9 | Usage records have a retention period, set for the deployment. A tenant's period can be shorter. | Must |

### 7.6 Quotas

| ID | Requirement | Priority |
|---|---|---|
| GW-QTA-1 | A tenant can have quotas: tokens and cost in a day and in a month. A call that would exceed a quota is refused with an error that names the quota and says when to retry. Other tenants are unaffected. | Must |
| GW-QTA-2 | A quota is applied before a call is sent, from counters that are no older than a configurable bound. A call that was admitted is finished and counted. | Must |
| GW-QTA-3 | A warning is raised once in a period when a tenant passes a configurable share of a quota. The default is 80%. | Should |
| GW-QTA-4 | A quota counts the calls of every product that uses the gateway for that tenant. | Must |

### 7.7 Multi-tenancy

| ID | Requirement | Priority |
|---|---|---|
| GW-TEN-1 | Every call, tenant connection, usage record and quota belongs to exactly one tenant. A request that names no tenant is refused. A host that declares itself single-tenant gets one default tenant and needs no tenancy code. | Must |
| GW-TEN-2 | Each tenant has its own settings, layered over the deployment's: its connections and credentials, the models it may use, its rate limits, its quotas, content capture and retention. A tenant setting cannot permit what the deployment forbids. | Must |
| GW-TEN-3 | A provider client that holds a tenant's credential, a cache entry and a rate-limit counter are never shared between tenants. | Must |
| GW-TEN-4 | Every operation of a store interface takes the tenant as a required argument. The PostgreSQL implementation enforces isolation in the database with row-level security on every tenant-owned table, in addition to the checks in code. | Must |
| GW-TEN-5 | A tenant isolation test suite attempts reads and writes across tenants, including with guessed identifiers, and runs against every store adapter as part of its conformance suite. | Must |
| GW-TEN-6 | All that the gateway holds for a tenant can be deleted and can be exported. | Must |
| GW-TEN-7 | A change to a tenant's settings applies to calls that start after it, without a restart. | Should |
| GW-TEN-8 | An operation that spans tenants, such as reading the usage of all tenants, exists only as a management operation with a permission of its own, and is audited. | Must |

### 7.8 Security

| ID | Requirement | Priority |
|---|---|---|
| GW-SEC-1 | Credentials come from the host's secret provider. They are never written to a model's context, to logs, traces, usage records or the audit trail. | Must |
| GW-SEC-2 | A credential is fetched when it is needed and kept no longer than a configurable period, so that a rotated credential takes effect without a restart. | Should |
| GW-SEC-3 | An endpoint that comes from a tenant's settings passes an outbound guard that the host supplies, under the rules of the suite contract. Where no guard is registered, a tenant's own endpoint is refused. | Must |
| GW-SEC-4 | Connections that the gateway opens use TLS by default. A plain-text connection needs an explicit setting on that connection. | Must |
| GW-SEC-5 | Prompt and response content is left out of telemetry unless the operator and the tenant both turn it on. | Must |
| GW-SEC-6 | A host can register a redaction step that runs on content before it is sent to a model, and before content is exported as telemetry. | Should |
| GW-SEC-7 | The host authenticates its callers. The gateway authorises: reading usage, changing a tenant's settings, changing prices and checking a connection each need a named permission, checked through an interface that the host implements. | Must |
| GW-SEC-8 | A change of settings, a change of prices and a refused authorisation are written to the audit trail of the deployment, through an interface. The gateway keeps no audit store of its own. | Must |
| GW-SEC-9 | When a tenant check, a policy or a quota cannot be evaluated, because of an error or a timeout, the call is refused. | Must |
| GW-SEC-10 | The gateway sends data to the providers that the operator and the tenant configured, and to no one else. It sends nothing to its authors. | Must |

### 7.9 Storage

| ID | Requirement | Priority |
|---|---|---|
| GW-STO-1 | What the gateway keeps is behind store interfaces: the ledger and the quota counters, and tenants' settings. Version 1.0 ships in-memory implementations, and PostgreSQL implementations, which are the default for durable use. | Must |
| GW-STO-2 | PostgreSQL is the only service that the gateway may need. Its tables live in a schema of their own, `prism_gateway`, in the database that the other Prism products use, so that one backup covers all of them. No extension is required. | Must |
| GW-STO-3 | Schema changes ship as versioned migrations, applied by one tool under a privileged database role, so that the role the gateway runs under cannot change the schema. A host refuses to start against a schema version that it does not support. | Must |
| GW-STO-4 | Instances of two consecutive minor versions can run against the same database during a rolling upgrade. | Should |
| GW-STO-5 | A host that needs no ledger can run the gateway with no store at all. Usage then goes to the caller and to the registered sinks, and quotas are off. | Must |

### 7.10 Observability

| ID | Requirement | Priority |
|---|---|---|
| GW-OBS-1 | The gateway emits an OpenTelemetry span for each attempt of a model call, following the OpenTelemetry generative AI semantic conventions, with the tenant and the caller's tags. | Must |
| GW-OBS-2 | The gateway emits metrics for tokens, cost, latency, errors, retries, fallbacks, waits for rate limits and refusals by quota, broken down by model, connection and feature, and by tenant when the operator turns that on. | Must |
| GW-OBS-3 | Logs are structured and carry the trace identifier and the tenant. | Must |
| GW-OBS-4 | The gateway contributes .NET health checks for its store, and on request for a connection. | Should |

### 7.11 Extensibility and testing

| ID | Requirement | Priority |
|---|---|---|
| GW-EXT-1 | Providers, store adapters, token counters, usage sinks and redactors are each defined by a public interface and can be replaced by the host. | Must |
| GW-EXT-2 | Releases follow semantic versioning. The public API changes incompatibly only in a major release. | Must |
| GW-EXT-3 | Failures are reported as a documented set of error types with stable codes. Each states whether a retry can succeed. | Must |
| GW-EXT-4 | Each extension point for providers and store adapters has a conformance suite, published as a test package, that every implementation must pass, whoever wrote it. | Must |
| GW-EXT-5 | Configuration is validated when the host starts, and each error names the setting and the fix. | Must |
| GW-TST-1 | The gateway ships a scripted chat model and a deterministic embedding generator, so that a consumer can be tested without network access. | Must |
| GW-TST-2 | A developer can record the model exchanges of a run and replay them in a test. | Should |
| GW-TST-3 | Test doubles are provided for a provider that cannot be reached, for a usage sink and for the clock. | Should |

### 7.12 Serving over HTTP

The gateway is a library first (decision G2). These requirements describe an optional package for callers that are not .NET code, and for a deployment that wants one point through which model traffic leaves.

| ID | Requirement | Priority |
|---|---|---|
| GW-SRV-1 | An optional server package exposes chat and embeddings over HTTP in the form of OpenAI's API, with streaming, so that a client written for that API works against the gateway under the same policy. | Should |
| GW-SRV-2 | Every request is authenticated by the host's schemes, and its tenant is resolved from the credential. | Should |
| GW-SRV-3 | Management routes read usage, read and change a tenant's settings, and check a connection. Each needs its permission (GW-SEC-7). | Should |
| GW-SRV-4 | A reference host is published as a container image. | Could |

### 7.13 Developer experience

| ID | Requirement | Priority |
|---|---|---|
| GW-DX-1 | The gateway works with no external service other than a model provider, with its in-memory stores and connections from configuration. | Must |
| GW-DX-2 | Documentation covers a quick start, a guide for each area in section 7, a full API reference and an operations guide. Verified by review. | Must |
| GW-DX-3 | A working chat client takes no more than 10 lines of application code. Verified by the quick-start sample. | Should |
| GW-DX-4 | A command-line tool applies the migrations (GW-STO-3), checks a connection and prints a usage report. | Should |

### 7.14 What each product does

Decision G1 holds only if each product gives up its own path to a model. These are conditions on the three products. They are verified in each product, by an architecture rule that fails the build when a model client is made anywhere but through the gateway.

| ID | Condition | On |
|---|---|---|
| GW-ADP-1 | Prism-Agents obtains every chat client from the gateway. It keeps what belongs to a run: the budget of a run, the record of each response, and the strategy that keeps history within a model's window. It builds no provider package, no retry of a model call and no price table. | Prism-Agents |
| GW-ADP-2 | Prism-RAG obtains its chat, embedding and reranking models from the gateway. It keeps the provider instances of a workspace, its default models and its playground, and supplies them to the gateway through the interface of GW-PRV-5. Its own gateway is removed after one release that offers both. | Prism-RAG |
| GW-ADP-3 | The model node of Prism AI Workflow obtains its client from the gateway. Its own pricing is frozen and then removed. | Prism AI Workflow |
| GW-ADP-4 | A suite release names one version of Prism Gateway, and all three products build and pass against it. | The suite |

## 8. Non-functional requirements

### 8.1 Performance

| ID | Requirement | Priority |
|---|---|---|
| GW-NFR-PERF-1 | The gateway's overhead for a chat call, not counting the provider's time, is at most 2 ms at the 95th percentile with the in-memory store. | Must |
| GW-NFR-PERF-2 | A streamed update leaves the gateway within 1 ms of its arrival at the 95th percentile. | Must |
| GW-NFR-PERF-3 | One process sustains at least 1,000 concurrent calls that are waiting on providers, without one blocked thread per call. | Should |
| GW-NFR-PERF-4 | With the PostgreSQL store, on the reference deployment that the test plan defines, recording usage adds at most 1 ms to a call at the 95th percentile. | Should |

### 8.2 Reliability

| ID | Requirement | Priority |
|---|---|---|
| GW-NFR-REL-1 | Failure of a telemetry exporter, a usage sink or another optional component does not fail a call. | Must |
| GW-NFR-REL-2 | Every network call the gateway makes has a timeout by default. | Must |
| GW-NFR-REL-3 | A process that stops without warning loses the usage records of at most a configurable interval, two seconds by default. A process that shuts down in order loses none. | Must |

### 8.3 Scalability

| ID | Requirement | Priority |
|---|---|---|
| GW-NFR-SCL-1 | A process keeps no state that another instance needs for a correct answer. Quota counters are shared through the store. Rate limits are kept for each process unless a shared limiter is configured, and the documentation says so. | Must |
| GW-NFR-SCL-2 | A tenant that runs at its limits adds no more than 10% to the gateway's overhead for another tenant at the 95th percentile. | Should |

### 8.4 Security and privacy

| ID | Requirement | Priority |
|---|---|---|
| GW-NFR-SEC-1 | Releases are signed and ship with a software bill of materials. A known high or critical vulnerability in a dependency blocks a release. Verified in the release pipeline. | Should |
| GW-NFR-SEC-2 | The project publishes a security policy with a private channel for reporting vulnerabilities. Verified by review. | Should |

### 8.5 Maintainability and portability

| ID | Requirement | Priority |
|---|---|---|
| GW-NFR-MNT-1 | Automated tests cover at least 80% of the lines in the core packages. | Must |
| GW-NFR-MNT-2 | Every public type and member has reference documentation. | Must |
| GW-NFR-MNT-3 | Packages target .NET 10, the current long-term-support release, and are tested on every .NET version that Microsoft supports when a release ships. | Must |
| GW-NFR-PRT-1 | The gateway runs on Windows, Linux and macOS, and in a Linux container. | Must |

### 8.6 Licensing and distribution

| ID | Requirement | Priority |
|---|---|---|
| GW-NFR-LIC-1 | Source and packages are released under the Apache License 2.0. The repository has LICENSE and NOTICE files, and each package declares the licence expression `Apache-2.0`. Verified by review. | Must |
| GW-NFR-LIC-2 | Packages that a deployment must install depend only on components whose licences permit redistribution under Apache-2.0 terms. Verified by a build gate. | Must |
| GW-NFR-LIC-3 | Each release includes a generated list of third-party components and their licences. | Should |

## 9. SOC 2 alignment

A library cannot hold a SOC 2 report. As in Prism-Agents, the aim is that an operator whose service is examined finds these technical controls in the component. The suite keeps one control mapping, and this table is Prism Gateway's part of it.

| Criteria | Control that the gateway supplies | Requirements |
|---|---|---|
| CC6.1 to CC6.3, logical access | Tenant isolation, a tenant's own credentials, authorised management operations | GW-TEN-1 to GW-TEN-4, GW-TEN-8, GW-SEC-7 |
| CC6.6 and CC6.7, boundaries and transmission | TLS, a guard on a tenant's endpoints, credentials kept out of content and logs, a known list of destinations | GW-SEC-1, GW-SEC-3, GW-SEC-4, GW-SEC-10 |
| CC7.1 and CC7.2, detection and monitoring | Traces, metrics, health checks, audited changes | GW-OBS-1 to GW-OBS-4, GW-SEC-8 |
| A1, availability | Quotas, rate limits, timeouts, fallback | GW-QTA-1, GW-RES-1 to GW-RES-5, GW-NFR-SCL-2 |
| C1, confidentiality | Content kept out of telemetry and out of usage records, retention, deletion | GW-SEC-5, GW-USE-6, GW-USE-9, GW-TEN-6 |

## 10. Release criteria

Version 1.0 is ready when all of these hold:

1. Every Must requirement has a passing verification. Each Should requirement that slipped is recorded with its reason.
2. The supported providers pass their conformance suites, for chat and for embeddings, on every supported .NET version, on Windows, Linux and macOS.
3. The PostgreSQL stores pass their conformance suite and the tenant isolation suite.
4. Prism-Agents builds and passes its own suites on the gateway (GW-ADP-1).
5. Each extracted part has passed the kit it passed in Prism-RAG (GW-PLT-10).
6. A security review of credentials, tenancy and the guard on tenants' endpoints has no open finding of high severity.
7. The documentation of GW-DX-2 is complete.

## 11. Out of scope

- The agent loop, tool calling policy, guardrails and approval. Prism-Agents provides these.
- Retrieval, ingestion and prompt templates. Prism-RAG provides these.
- Training, fine-tuning or hosting models.
- Speech recognition, speech synthesis and document recognition, in version 1.0 (decision G4).
- A user interface. The operator's screens are a product's.
- Client libraries for languages other than .NET. Such a caller uses the HTTP form of section 7.12.
- Invoicing. The gateway records usage and estimated cost, and a provider's invoice may differ.
- A cache of responses by meaning.

## 12. What changes in the other products

| Product | Change |
|---|---|
| Prism-Agents | Its requirements for model providers are delivered by the gateway, and its design keeps only what belongs to a run. Its provider packages, its retry and fallback, its price table and its conformance suite for models are not built. |
| Prism-RAG | Adopts the gateway when it adopts Prism-Agents, after its release 1.0. Until then it runs on the gateway it has. |
| Prism AI Workflow | Its model node takes its client from the gateway. |
| The suite | The suite architecture names three products and says that it adds no fourth. It has to be revised: Prism Gateway is a fourth component, beneath the other three. |

## 13. Open questions

| # | Question | Requirements affected |
|---|---|---|
| 1 | Is the gateway a fourth product of the suite with a release of its own, or a shared component that is released with one of the three? It lives in the suite's one repository, beside the three products, and a release of its own is assumed. | GW-ADP-4 |
| 2 | Is reranking in version 1.0? `Microsoft.Extensions.AI` has no interface for it, so the gateway would define one. | GW-PRV-11 |
| 3 | Where do a tenant's connections live when Prism-RAG is the host: in Prism-RAG's own tables, supplied through an interface, as assumed, or in the gateway's? | GW-PRV-5, GW-TEN-2 |
| 4 | Is losing up to two seconds of usage records on a crash acceptable, in return for a call that never waits for the ledger? The alternative is a write for every call before it returns. | GW-USE-5, GW-NFR-REL-3 |
| 5 | Is a rate limit that is kept for each process enough for 1.0, or must it be shared between instances? | GW-RES-5, GW-NFR-SCL-1 |
| 6 | Is the HTTP form in version 1.0? | Section 7.12 |
| 7 | Does the audit trail stay with Prism-Agents, so that the gateway writes into it through an interface, as assumed? | GW-SEC-8 |

## 14. Revision history

| Version | Date | Change |
|---|---|---|
| 0.1 | 2026-12-22 | First draft, after the owner's decision that the model gateway leaves Prism-Agents and becomes a component of its own. |

## 15. References

- The Prism AI suite: [strategic product architecture](../../docs/architecture/prism-suite-architecture.md) and [simplification plan](../../docs/design-changes/prism-suite-simplification-plan.md).
- Prism-Agents: [system requirements](../../Prism-Agents/requirements/system-requirements.md), sections 7.2 and 7.19.
- This component: [architecture](../architecture/prism-gateway-architecture.md) and [design](../design/README.md).
- `Microsoft.Extensions.AI`: <https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai>.
