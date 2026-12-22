# 09 — Architecture Decision Records

Each record gives the context, the decision, the alternatives weighed and the consequences. A decision changes only through a new record that supersedes it.

Status is one of two. **Accepted** records a decision that the owner has taken. **Proposed** records a position that this design takes and that the owner has not yet confirmed: decisions G2 to G9 of the [requirements](../requirements/system-requirements.md), and the choices the design made beneath them. The design documents are written as if every proposed record stands, so that each can be reviewed as a whole.

| ADR | Title | Status |
|---|---|---|
| [001](#adr-001--a-component-of-its-own-beneath-the-three-products) | A component of its own, beneath the three products | Accepted (G1) |
| [002](#adr-002--a-library-first-an-http-form-is-optional) | A library first; an HTTP form is optional | Proposed (G2) |
| [003](#adr-003--built-on-microsoftextensionsai-alone) | Built on `Microsoft.Extensions.AI` alone | Proposed (G3) |
| [004](#adr-004--package-namespace-and-schema-names) | Package, namespace and schema names | Proposed (G9) |
| [005](#adr-005--version-10-is-extracted-from-prism-rags-gateway) | Version 1.0 is extracted from Prism-RAG's gateway | Proposed (G8) |
| [006](#adr-006--the-tenant-is-a-string-in-every-request) | The tenant is a string in every request | Proposed |
| [007](#adr-007--a-thin-client-for-each-request-over-cached-parts) | A thin client for each request, over cached parts | Proposed |
| [008](#adr-008--retry-in-a-decorator-at-one-level) | Retry in a decorator, at one level | Proposed |
| [009](#adr-009--fallback-over-a-route-and-never-for-embeddings) | Fallback over a route, and never for embeddings | Proposed |
| [010](#adr-010--usage-through-a-buffered-recorder-into-one-ledger) | Usage through a buffered recorder into one ledger | Proposed (open question 4) |
| [011](#adr-011--quotas-at-admission-from-shared-counters-of-bounded-age) | Quotas at admission, from shared counters of bounded age | Proposed |
| [012](#adr-012--rate-limits-are-kept-in-each-process) | Rate limits are kept in each process | Proposed (open question 5) |
| [013](#adr-013--the-postgresql-driver-directly-in-a-schema-of-its-own) | The PostgreSQL driver directly, in a schema of its own | Proposed |
| [014](#adr-014--host-interfaces-of-its-own-in-the-shapes-prism-agents-uses) | Host interfaces of its own, in the shapes Prism-Agents uses | Proposed |
| [015](#adr-015--an-interface-of-its-own-for-reranking) | An interface of its own for reranking | Proposed (open question 2) |
| [016](#adr-016--the-http-form-is-openais) | The HTTP form is OpenAI's | Proposed (open question 6) |
| [017](#adr-017--connections-can-come-from-the-host) | Connections can come from the host | Proposed (open question 3) |
| [018](#adr-018--prices-are-configuration-and-an-unknown-cost-is-not-zero) | Prices are configuration, and an unknown cost is not zero | Proposed |
| [019](#adr-019--one-family-of-exceptions-with-stable-codes) | One family of exceptions with stable codes | Proposed |
| [020](#adr-020--the-gateway-invokes-no-tools) | The gateway invokes no tools | Proposed |

---

## ADR-001 — A component of its own, beneath the three products

**Context.** Model access had three homes in the suite. Prism-RAG has a gateway that is built. Prism-Agents specified one, to be extracted from it. Prism AI Workflow has a model node with pricing of its own. The suite architecture gives every concern one owner, and it had given model access, usage and cost to Prism-Agents. That made Prism-RAG's embeddings and Prism AI Workflow's model node depend on the agent layer for something that has nothing to do with agents.

**Decision.** The owner decided on 2026-12-22 that model access is a component of its own, Prism Gateway, which every Prism product uses (decision G1). It sits beneath the other three, and none of them builds a model gateway ([08](08-extraction-and-adoption.md)).

**Alternatives.** *Keep it in Prism-Agents*: a product that needs only embeddings would take the agent runtime with it, and Prism AI Workflow, which sits below Prism-Agents, could not use it without a dependency that points up. *A shared source folder*: three copies that drift. *Leave three gateways*: three price tables, three sets of provider packages to patch, and no one place that knows what a tenant spent.

**Consequences.** There is one ledger, one set of credentials for models, one price table and one set of provider packages. The suite gains a fourth component to version and release, and its architecture, which says that it adds no fourth product, has to be revised. Prism-Agents' design shrinks to what belongs to a run.

## ADR-002 — A library first; an HTTP form is optional

**Context.** The word gateway suggests a service through which traffic passes. The suite's operating model allows one mandatory dependency, PostgreSQL, and its smallest profile is one container.

**Decision.** Prism Gateway is a set of libraries that a product embeds. A call to a model makes no extra network hop, and a deployment gains no service. A server package that speaks OpenAI's protocol is optional, for callers that are not .NET code and for a deployment that wants one point of egress ([07](07-hosting-observability-and-operations.md)).

**Alternatives.** *A service only*: a hop and a point of failure in front of every model call, a second mandatory service, and a streamed token that crosses one more process. *A library only*: nothing for a caller written in another language.

**Consequences.** Each process holds its own caches and rate-limit counters, so what must be shared, the ledger and the quota counters, is in the store (ADR-011, ADR-012). The policy is the same in both forms, because the server package is a thin layer over the same pipeline.

## ADR-003 — Built on `Microsoft.Extensions.AI` alone

**Context.** Dependencies in the suite point down. Prism AI Workflow is the lowest product, and its model node needs a model too. `Microsoft.Extensions.AI` defines the model interfaces that all three products already use.

**Decision.** The core packages reference `Microsoft.Extensions.AI` and the .NET hosting abstractions, and nothing else: no Agent Framework package and no Prism product. A model is an `IChatClient` or an `IEmbeddingGenerator`, and no interface of the gateway stands in for one ([01](01-solution-structure-and-contracts.md), section 3).

**Alternatives.** *Depend on Agent Framework*: the gateway would have to move with a framework that releases every ten days, for nothing it uses. *Own model interfaces*: every consumer would adapt twice.

**Consequences.** Any code that accepts an `IChatClient` can use a client of the gateway. The gateway offers nothing that those interfaces cannot carry except through documented additions: the usage on a response, and the request that asks for a client.

## ADR-004 — Package, namespace and schema names

**Context.** Prism AI Workflow publishes `PrismAI.Workflow` with namespaces `Prism.Workflows`. Prism-Agents proposes `PrismAI.Agents` and `Prism.Agents`. The suite contract fixes the forms of telemetry names and configuration keys.

**Decision.** Packages are `PrismAI.Gateway.*`, assemblies and namespaces `Prism.Gateway.*`, the schema `prism_gateway`, the telemetry source and meter `Prism.Gateway` with metrics `prism.gateway.*`, configuration under `Prism:Gateway:`, and the tool `prism-gateway`.

**Alternatives.** *`PrismAI.Models`*: says what it reaches, not what it is, and collides with the word model in every other sense. *Keep `PrismAI.Agents.Models`*: contradicts ADR-001.

**Consequences.** The four components are found under one prefix. A rename after the first release is a breaking change, so the names need the owner's confirmation before a package is published.

## ADR-005 — Version 1.0 is extracted from Prism-RAG's gateway

**Context.** Prism-RAG's model gateway is built and passes its checks: the decorators, four provider plugins with error mapping, usage metering with a channel and a flush service, rate limiting with lanes, token counting, test doubles and two conformance kits. Prism-Agents was to be extracted from the same code, and the simplification plan asks for a spike that lifts the model gateway into an empty solution before anything else is moved.

**Decision.** Move what exists behind named replacements for Prism-RAG's own types, prove each part with the kit it passed before the kit grows, rewrite three parts with their reasons recorded, and build new what Prism-RAG does not have: prices and cost, quotas inside the gateway, the tenant as a concept of the library, routes, the deadline and the HTTP form ([08](08-extraction-and-adoption.md)).

**Alternatives.** *Write it fresh*: a second implementation of code that works. *Extract before Prism-RAG 1.0 ships*: puts that release at risk.

**Consequences.** The spike of the simplification plan becomes the first step of Prism Gateway. Prism-RAG runs two gateways for one release while it moves over.

## ADR-006 — The tenant is a string in every request

**Context.** Prism-RAG's gateway reads the workspace from a static scope. Each product has its own type for the tenant. A scope that is ambient is the kind of thing that is forgotten once.

**Decision.** Every `ModelRequest` names the tenant, as text. Nothing in the gateway reads a tenant from an ambient place, and a request without one is refused ([06](06-tenancy-and-security.md), section 1).

**Alternatives.** *An ambient scope*: one missing scope sends a call out under another tenant's credential. *A tenant type of the gateway's own*: three products would convert at every call for no gain.

**Consequences.** The moved code loses its static scope. A consumer cannot ask for a model without saying for whom.

## ADR-007 — A thin client for each request, over cached parts

**Context.** A provider's client is expensive to make and holds a credential. The tenant, the feature, the tags and the deadline differ from call to call.

**Decision.** The decorators that hold no state of a call are built once for a tenant, a connection, a model, a credential version and a content-capture choice, and cached. Three decorators that carry the request are made for each request and wrap the cached part ([02](02-call-pipeline.md), section 2).

**Alternatives.** *One client per call, built whole*: a connection and a credential fetch for every call. *One client per model for everyone*: a tenant's credential in a client that another tenant could be handed.

**Consequences.** Asking for a client is cheap enough to do for every call. The tenant is part of every cache key, so a client is never shared between tenants.

## ADR-008 — Retry in a decorator, at one level

**Context.** Prism-RAG retries in a resilience handler on each provider's HTTP client. Without a rule a call can be retried by an SDK, by an HTTP handler, by the gateway and by its consumer.

**Decision.** A model call is retried by the gateway's `RetryChatClient` and nowhere else. Each provider package switches its SDK's retries off, and a consumer is told by the exception whether a retry can succeed ([02](02-call-pipeline.md), section 5).

**Alternatives.** *Keep the HTTP handler*: the core would depend on an HTTP stack, a third party's provider need not have one, and a retry there cannot see the request's deadline. *Leave it to consumers*: three policies.

**Consequences.** The number of attempts and the longest wait are known and bounded by the deadline. This is one of the three rewrites.

## ADR-009 — Fallback over a route, and never for embeddings

**Context.** Prism-RAG fails over across a workspace's model group. Prism-Agents lets an agent name an ordered list of fallback models. Two embedding models produce vectors that cannot be compared.

**Decision.** A route is an ordered list of models, defined for the deployment, for a tenant or by the request itself. The next model is tried only after a failure that may pass, never after the first update of a stream has been delivered, and never after a refused credential or an invalid request. An embedding request never falls back.

**Alternatives.** *Fall back on any failure*: another model would hide a fault that someone has to fix. *Fall back for embeddings*: an index with vectors from two models, silently wrong.

**Consequences.** Each model that was tried has a usage record of its own, and the response names the model that answered.

## ADR-010 — Usage through a buffered recorder into one ledger

**Context.** Every model call of a deployment is to be recorded in one place. A model call takes seconds and a write takes a millisecond, but an ingestion run makes thousands of embedding calls, and a ledger that is down must not stop a tenant's work. Open question 4 asks whether a bounded loss on a crash is acceptable.

**Decision.** The metering decorator hands each record to a recorder with a bounded channel, which a background service flushes in batches into the ledger, in the same transaction as the quota counters. A call waits for a full channel for at most a short, configured time, and a record that cannot be queued is dropped and counted. A process that stops without warning loses at most one flush interval of records, and an ordered shutdown loses none ([04](04-usage-cost-and-quotas.md), section 5).

**Alternatives.** *A write before every call returns*: exact, but every call waits for the database, and a slow ledger slows every model call. *Best effort to sinks only*: no place that knows what a tenant spent.

**Consequences.** The ledger can be up to one interval behind, and so can a quota (ADR-011). A consumer that needs an exact figure for its own unit of work has it: the usage is returned with each response, and Prism-Agents commits it with its step.

## ADR-011 — Quotas at admission, from shared counters of bounded age

**Context.** A tenant's quota has to count the calls of every product and of every instance. A check that read the database before every call would add a round trip to each.

**Decision.** A quota is checked before a call is sent, from counters read through the store and cached for a few seconds, plus what this process has recorded and not yet flushed. A call that was admitted is finished and counted.

**Alternatives.** *An exact check per call*: a round trip and a lock on a hot row for every model call. *A check after the call*: the tenant has already spent.

**Consequences.** A tenant can pass a quota by what its calls in flight cost, across instances, within the age of the counters. The overshoot is bounded and documented.

## ADR-012 — Rate limits are kept in each process

**Context.** A rate limit protects a provider's account from too many requests a minute. A limit shared between instances needs a store on the path of every call. Open question 5 asks whether that is needed for 1.0.

**Decision.** Token buckets are kept in each process, for a tenant on a connection. An operator divides a provider's limit by the number of instances. A shared limiter is left for a later version.

**Alternatives.** *PostgreSQL as the limiter*: a round trip for every call. *A cache service*: a second mandatory dependency.

**Consequences.** The effective limit moves with the number of instances. The provider's own refusal is still honoured: a throttled call is retried after the provider's delay.

## ADR-013 — The PostgreSQL driver directly, in a schema of its own

**Context.** The suite contract gives a deployment one database with a schema per product and row-level security on every tenant-owned table. What the gateway stores is narrow: appended usage records, counters and versioned settings.

**Decision.** The PostgreSQL stores use Npgsql with hand-written SQL, in the schema `prism_gateway`, with four row-level policies per table under the two session settings that Prism-Agents proposes for the suite. The schema is a set of versioned SQL migrations, applied by a tool under an owner role ([05](05-data-design.md)).

**Alternatives.** *An object-relational mapper*, as Prism-RAG uses: a dependency and a model for a handful of statements. *The gateway's tables in a product's schema*: the gateway would depend on that product.

**Consequences.** The application role cannot change the schema. One backup of the database covers every Prism component. Persistence is one of the three rewrites.

## ADR-014 — Host interfaces of its own, in the shapes Prism-Agents uses

**Context.** The gateway needs a secret provider, an authorizer, a guard for endpoints, a redactor and a place for audit records. Prism-Agents declares interfaces for the same purposes, and sits above the gateway. The suite keeps products consistent through a written contract and not through a shared library.

**Decision.** The gateway declares its own host interfaces, with the same shapes, and gives each a safe default. One class of a host can implement both, and Prism-Agents registers adapters for its own ([06](06-tenancy-and-security.md)).

**Alternatives.** *Use Prism-Agents' interfaces*: the dependency would point up. *A shared abstractions package for the suite*: a fifth code base to version.

**Consequences.** A host that uses the gateway alone needs no Prism-Agents package. The defaults fail closed: no authorizer grants nothing, and no guard refuses every endpoint that a tenant supplies.

## ADR-015 — An interface of its own for reranking

**Context.** Prism-RAG reranks passages, and wants that use recorded like any other. `Microsoft.Extensions.AI` defines no interface for reranking. Open question 2 asks whether reranking is in 1.0.

**Decision.** The gateway defines `IReranker`, moved from Prism-RAG, as a Should. It is the one place where the gateway declares a model interface, and it is replaced when the framework supplies one.

**Alternatives.** *Leave reranking in Prism-RAG*: a second path to a provider, outside the ledger. *Model it as a chat call*: no provider offers it that way.

**Consequences.** A reranking call passes quota, metering, retry and rate limiting. The interface is the gateway's to keep compatible.

## ADR-016 — The HTTP form is OpenAI's

**Context.** A caller that is not .NET needs a protocol. Many client libraries and tools already speak OpenAI's. Open question 6 asks whether the HTTP form is in 1.0.

**Decision.** The optional server package exposes chat and embeddings in OpenAI's form, with streaming, and adds management routes of its own. The gateway's own fields travel in headers.

**Alternatives.** *A protocol of its own*: a client to write for every language. *No HTTP form*: decision G2 already makes it optional, and without it the gateway serves .NET alone.

**Consequences.** A deployment can also reach a gateway host through the gateway's own OpenAI-compatible provider. The form limits what can be expressed: what OpenAI's protocol cannot carry is not offered over HTTP.

## ADR-017 — Connections can come from the host

**Context.** Prism-RAG keeps the provider instances of a workspace, its default models and its screens for them, and the simplification plan says that they stay there because they are the product. The gateway has a store for a tenant's settings of its own. Open question 3 asks which is the source when Prism-RAG is the host.

**Decision.** A host can supply connections, models and defaults through `IConnectionSource`. The default source is the deployment's configuration and the gateway's own tenant settings ([03](03-providers-and-catalogue.md), section 2).

**Alternatives.** *The gateway's store only*: Prism-RAG's screens would write into another component's tables. *Prism-RAG hands over a finished client*: its calls would bypass the gateway's pipeline.

**Consequences.** There is one path for a call whatever the source of its connection. A host's source is trusted as the operator's configuration is, so the narrowing rule for tenants is the host's to keep where it supplies a tenant's connections.

## ADR-018 — Prices are configuration, and an unknown cost is not zero

**Context.** Prism-RAG has no prices. Providers change them without notice, and a deployment may have negotiated its own.

**Decision.** The price table is configuration that the operator keeps, read so that a change applies to the next call. A usage record states the version of the table. A model without a price has a null cost, which is shown as unknown and never summed as zero. Cost is called an estimate everywhere.

**Alternatives.** *Ship prices with the packages*: wrong the day a provider changes them, with nobody told. *Zero for an unknown price*: a report that understates spend without saying so.

**Consequences.** A cost quota needs a price for every model the tenant can use, and that is checked when the quota is set. The operator owns the accuracy of the figures.

## ADR-019 — One family of exceptions with stable codes

**Context.** Prism-RAG's plugins throw a family of port exceptions, which a mapping turns into its result type. Three consumers will catch the gateway's failures.

**Decision.** Every failure is a `ModelException` with a stable code and a flag that says whether a retry can succeed. A provider package throws only the seven that describe a provider's failure, and never lets an SDK's exception escape ([01](01-solution-structure-and-contracts.md), section 7).

**Alternatives.** *A result type*: not the convention of the interfaces the gateway returns, which throw. *The SDKs' own exceptions*: a consumer would depend on every provider.

**Consequences.** A consumer handles one family. The codes are a public contract: a test fails when one is removed or renamed.

## ADR-020 — The gateway invokes no tools

**Context.** Prism-RAG's chat pipeline includes the framework's function-invoking client when a call carries tools. In Prism-Agents every tool call must pass a policy, an approval and an audit that belong to the agent layer.

**Decision.** The gateway passes tool declarations to the model and returns the model's tool calls as content. It contains no function-invoking client. The tool loop is the consumer's.

**Alternatives.** *Keep the function-invoking client in the pipeline*: tools would run beneath a consumer's policy, and Prism-Agents would have two such clients in one call path, which is what its extraction removes.

**Consequences.** A consumer that wants the framework's loop adds the framework's client above the gateway's, as Prism-Agents does. The gateway's usage record covers one model call, never a loop.
