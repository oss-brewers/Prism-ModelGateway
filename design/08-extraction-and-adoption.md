# 08 — Extraction and Adoption

This document specifies where the code of version 1.0 comes from and what each Prism product changes to use it: what moves from Prism-RAG's model gateway, what is rewritten and why, what is new, how parity is proved, the code a consumer writes, the order of the work, and what the suite's own documents must change. It satisfies GW-PLT-9, GW-PLT-10, GW-API-7 and section 7.14 of the [requirements](../requirements/system-requirements.md).

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations. Nothing described here has been moved or compiled. The reading of Prism-RAG's code is of its state on 2026-12-22, before its release 1.0, and is repeated against the released code before work starts.

## 1. The principle

Version 1.0 is built by extraction from Prism-RAG's model gateway, after Prism-RAG 1.0 has shipped (decision G8, GW-PLT-9). A part is moved when it can be moved, and rewritten only when moving it is shown to cost more. Each rewrite has its reason recorded here, and the record is reviewed.

| Term | Meaning |
|---|---|
| Moved | The code is taken with its tests. Namespaces, identifiers and the error type change; behaviour does not |
| Widened | Moved, and then given something it did not have: a tenant where it had a workspace, a deadline, a tag |
| Rewritten | The behaviour is kept and the code is new, for a stated reason |
| New | Prism-RAG's gateway has no such thing |

Prism-RAG's gateway is the module `PrismRag.Models`, with its contracts, its provider plugins and the parts of its infrastructure that serve it. About 43 files are concerned, of which 9 are the core of the pipeline. Its pipeline types are internal to the module, so moving them is a change of visibility and of dependencies, not of design.

## 2. What moves

| Part in Prism-RAG | Becomes in Prism Gateway | Treatment | What changes |
|---|---|---|---|
| `UsageMeteringChatClient` and its embedding counterpart | The same names, decorator 3 of [02](02-call-pipeline.md), section 1 | Widened | Builds a `UsageRecord` with cost, tags and attempts; attaches `ModelCallUsage` to the response; checks capabilities before a call |
| `RateLimitingChatClient`, `TokenBucket`, `InstanceBudget`, `RateLimiterRegistry` | `RateLimitingChatClient` and the buckets of [02](02-call-pipeline.md), section 8 | Widened | Keyed by tenant and connection, where it was keyed by provider instance. The two lanes and the reserve-then-reconcile rule are unchanged. It honours the deadline |
| `RedactionChatClient` | The same name, decorator 5 | Moved | Takes the gateway's `IRedactor` |
| `ModelMetadataChatClient` | The same name, decorator 7 | Moved | — |
| `BatchingEmbeddingGenerator` | The same name | Moved | The limits become a setting of the connection |
| `ModelGroupFailoverChatClient` | `FallbackChatClient` | Widened | Works over a `ResolvedRoute`, where it worked over a model group of a workspace. Still never after the first streamed update. Gains the rule that a refused credential and an invalid request do not fall back, and the deadline |
| `ChatClientPipelineBuilder`, `EmbeddingPipelineBuilder`, `ChatPipelineSelector`, `SharedChatClient` | The pipeline builders and `ModelClientCache` of [03](03-providers-and-catalogue.md), section 4 | Widened | The cache key gains the tenant, the connection's version and the settings version. `RetryChatClient` enters the cached part |
| `ModelClientCache`, `ModelClientKey` | The same names | Widened | As above. The sliding expiry of 30 minutes is kept. Expiry by the age of the credential is added |
| `IModelProviderPlugin`, `IChatModelFactory`, `IEmbeddingModelFactory`, `IRerankModelFactory` | `IModelProvider`, `IChatModelProvider`, `IEmbeddingModelProvider`, `IRerankModelProvider` ([03](03-providers-and-catalogue.md), section 1) | Widened | One interface family in place of a plugin with factories. `ProviderInstance` becomes `ConnectionContext`. The plugin host of Prism-RAG is not needed: a provider is registered with the builder |
| The Anthropic, OpenAI, OpenAI-compatible and Ollama plugins, with `ProviderErrorChatClient`, `ErrorMappingChatClient`, `QuirksChatClient`, `OllamaErrorMappingChatClient` and the embedding generators | The three provider packages of [03](03-providers-and-catalogue.md), section 9 | Moved | They throw `ModelException` types in place of port exceptions. The compatible plugin joins the OpenAI package. `CompatibleQuirks` becomes the `Quirks` settings. The HTTP client comes from the gateway's transport |
| `ModelDescriptor`, `ModelCapabilities`, `ModelUse`, `ModelLane`, `ModelRef` | The records of [01](01-solution-structure-and-contracts.md), section 4 | Widened | `ModelRef` is `connection/model`, where it was `model@instance@provider`. Capabilities lose the kinds (chat, embedding, rerank), which become `ModelKind`, and the kinds that are out of scope. `ModelUse` gains tags |
| `ITokenCounter`, `ITokenCounterProvider`, the approximate counter and the exact ones | `ITokenCounter`, `IModelCatalogue.GetTokenCounter` and the tokenizers package ([03](03-providers-and-catalogue.md), section 8) | Moved | `Truncate` and `Split` stay in Prism-RAG, which is their one user |
| The model listing with its 10-minute cache, and the presets files | The catalogue's third and fourth sources ([03](03-providers-and-catalogue.md), section 5) | Moved | — |
| The error mapping: status to port exception, and `ModelErrors.From` | The table of [03](03-providers-and-catalogue.md), section 10 | Moved | One step in place of two: a provider throws the final exception. The codes `model.rate_limited`, `model.timeout`, `model.unavailable`, `model.auth_failed` and `model.bad_request` are kept as they are |
| The usage channel with its capacity, batch size and flush interval | `IUsageRecorder` and the flush service ([04](04-usage-cost-and-quotas.md), section 5) | Widened | The same three defaults. Gains the bound on the wait of a call, the count of dropped records and the ordered shutdown |
| The test doubles: the scripted chat client, the hash embedding generator, record and replay | `PrismAI.Gateway.Testing` ([10](10-test-strategy-and-conformance.md), section 4) | Moved | — |
| The kits `TCK-MODEL-CHAT` and `TCK-MODEL-EMBED` | `PrismAI.Gateway.Conformance` ([10](10-test-strategy-and-conformance.md), section 7) | Widened | The cases Prism-RAG has are kept unchanged. Cases are added for what is new |
| The tests of the module: pipeline order, metering, rate limiting, batching, failover, the client cache, telemetry shape, error mapping | The gateway's own unit and component tests | Moved | They are the first tests of each moved part (section 6) |

## 3. What is rewritten, and why

| Part | In Prism-RAG | In Prism Gateway | Reason |
|---|---|---|---|
| Retry and timeouts | An HTTP resilience handler beneath the SDK: a concurrency limiter, a total timeout, retry, a circuit breaker and an attempt timeout | `RetryChatClient` and `RetryEmbeddingGenerator`, decorators above the provider's client ([02](02-call-pipeline.md), section 5) | The core may not depend on an HTTP resilience stack (GW-PLT-3). A third party's provider need not speak HTTP. A retry must see the request's deadline and the gateway's error types, which a handler beneath the SDK cannot. The defaults are kept: 3 retries, 1 s base delay, 120 s for an attempt, 180 s in all |
| The circuit breaker | Part of the same handler | Not in version 1.0. GW-RES-9 is a Could | Fallback and the fail-fast interactive lane cover the need, and a breaker that is shared by tenants would let one tenant's failures rest a connection for all |
| The resolver | `ModelResolver`, which reads Prism-RAG's database context, takes the workspace from a static scope, and is invalidated by an integration event | The resolution of [03](03-providers-and-catalogue.md), section 3, over `IConnectionSource`, the tenant settings store and configuration | It is bound to Prism-RAG's tables, to its workspace scope and to its outbox. The gateway takes the tenant as an argument and may hold no ambient tenant (GW-TEN-1) |
| Persistence | An object-relational mapper over tables of the module | Keyed SQL over the schema `prism_gateway` ([05](05-data-design.md)) | The core and the store package may not depend on the mapper, and the tables are different: a ledger and quotas, not provider instances |
| The outbound guard for provider endpoints | A connect callback of Prism-RAG's HTTP client factory | The `IEndpointGuard` host interface, called by the gateway's transport ([06](06-tenancy-and-security.md), section 7) | The guard itself is extracted into Prism-Agents. The gateway depends on neither product, so it declares an interface that a host fills with that guard |

## 4. What is new

About half of version 1.0 is not in Prism-RAG's gateway.

| New in Prism Gateway | Requirements | Design |
|---|---|---|
| Prices and cost, with a price version on every record | GW-USE-2, GW-USE-3 | [04](04-usage-cost-and-quotas.md), section 4 |
| One ledger for the deployment, with roll-ups, reads, retention and forgetting | GW-USE-4, GW-USE-7, GW-USE-9 | [04](04-usage-cost-and-quotas.md), sections 6 to 11; [05](05-data-design.md) |
| Quotas for tokens and cost, and their warnings | GW-QTA-1 to GW-QTA-4 | [04](04-usage-cost-and-quotas.md), sections 9 and 10 |
| The tenant as a concept of the library, with settings that only narrow | GW-TEN-1 to GW-TEN-8 | [06](06-tenancy-and-security.md) |
| Usage returned to the caller with each response | GW-API-9 | [01](01-solution-structure-and-contracts.md), section 4 |
| The deadline of a request | GW-API-8 | [02](02-call-pipeline.md), section 7 |
| Tags on a request | GW-API-2 | [01](01-solution-structure-and-contracts.md), section 4 |
| Capability checks before a call, and the catalogue as a public service | GW-CAT-3, GW-CAT-4 | [03](03-providers-and-catalogue.md), sections 5 and 6 |
| Routes for the deployment and a request's own fallbacks | GW-API-10 | [03](03-providers-and-catalogue.md), section 7 |
| Authorised management operations and their audit | GW-SEC-7, GW-SEC-8 | [06](06-tenancy-and-security.md), sections 5 and 10 |
| The suites for stores and for tenant isolation | GW-EXT-4, GW-TEN-5 | [10](10-test-strategy-and-conformance.md), section 7 |
| The HTTP form and the command-line tool | GW-SRV-1 to GW-SRV-4, GW-DX-4 | [07](07-hosting-observability-and-operations.md), sections 7 and 8 |

## 5. What does not move

| Stays in Prism-RAG | Why |
|---|---|
| The `FunctionInvokingChatClient` that its pipeline holds for a call with tools | The tool loop is the consumer's. In the suite it is Prism-Agents' |
| Provider instances of a workspace, enabled models, default models and model groups, with their tables and screens | They are Prism-RAG's data and user interface. They reach the gateway through `IConnectionSource` (GW-PRV-5, GW-ADP-2) |
| The playground | A feature of the product |
| Speech recognition, speech synthesis and document recognition, with their factories | Out of scope for version 1.0 (decision G4). They are handed out bare by Prism-RAG as they are today |
| `Truncate` and `Split` of its token counter | Used by ingestion only |
| The account balance provider and the presets screens | Product features |

## 6. Parity

Each extracted part passes the conformance kit that it passed in Prism-RAG (GW-PLT-10).

| Step | Rule |
|---|---|
| 1 | Before a part is changed, it is moved with its tests, and the tests pass with no edit but namespaces, identifiers and error types |
| 2 | The provider packages pass `TCK-MODEL-CHAT` and `TCK-MODEL-EMBED` as those kits stand in Prism-RAG at the commit of its release 1.0. The kits are copied at that commit into a folder that is never edited, and run as `ExtractionParityTests` |
| 3 | Only then is a part widened, with new tests for what is added |
| 4 | A behaviour that differs on purpose is listed in the extraction record with the requirement that asked for it. A test of the kit that it invalidates is changed in the gateway's own copy, never in the frozen one, and the frozen test is marked as superseded with the reason |
| 5 | The extraction record is a file in the repository: for each part, the source files and their commit, the treatment, what was replaced, and the kit it passed. It is reviewed (GW-PLT-9) and is a release criterion |

Known differences on purpose, recorded now:

| Difference | Reason |
|---|---|
| Retry is above the provider's client, not beneath the SDK | Section 3 |
| No circuit breaker and no concurrency limiter on a connection | Section 3; GW-RES-9 is a Could |
| Redaction is beneath retry and above telemetry | The order of [02](02-call-pipeline.md), section 1. Prism-RAG already moved redaction above telemetry for the same reason: content that is captured must be content that was redacted |
| A model reference is `connection/model` | GW-PRV-3. Prism-RAG's source of connections translates its own three-part reference |
| A failed call that reached a provider has a usage record | GW-USE-1 |

## 7. Prism-Agents

Prism-Agents obtains every chat client from the gateway. It keeps what belongs to a run: the budget of a run, the record of each response, and the strategy that keeps history within a model's window. It builds no provider package, no retry of a model call and no price table (GW-ADP-1). Its design is in [Prism-Agents 05](../../Prism-Agents/design/05-model-gateway.md).

```csharp
// once, in the host
builder.Services.AddPrismGateway(builder.Configuration).AddAnthropic().AddPostgreSqlStores();
builder.Services.AddPrismAgents(builder.Configuration);      // registers its guard, redactor, secret provider and audit store behind the gateway's host interfaces

// for each step of a run
IChatClient model = await gateway.GetChatClientAsync(new ModelRequest
{
    Tenant = run.Tenant.Value,
    Target = agent.Model,                                    // a model, a route or the default
    Fallbacks = agent.FallbackModels,
    Requires = step.Requires,                                // tools, structured output, image input
    Deadline = run.Budget.ActiveTimeEndsAt,
    Use = new ModelUse("agents.run") { Tags = new() { RunId = run.Id, SessionId = run.Session, Agent = agent.Name, Step = step.Index, UserId = run.User } }
}, ct);

IChatClient stepClient = model.AsBuilder()                   // the consumer's own decorators, outside the gateway (GW-API-7)
    .Use(inner => new BudgetChatClient(inner, run.Budget))
    .Use(inner => new ContextStrategyChatClient(inner, agent.ContextStrategy))
    .Use(inner => new StepJournalChatClient(inner, journal))
    .UseFunctionInvocation()
    .Build();
```

**What a consumer's decorators can rely on (GW-API-7).** The full list is in [02](02-call-pipeline.md), section 11. In short:

| A consumer can rely on | Detail |
|---|---|
| The client is an `IChatClient` | It can be wrapped by any decorator of `Microsoft.Extensions.AI`, and passed to an Agent Framework agent |
| One call in is at most one answer out | The gateway does not loop, does not call tools and does not split a call. A retry or a fallback is invisible, except in `ModelCallUsage` |
| Nothing above is retried | A decorator above the gateway sees one call and one response or one exception. It must not retry a `ModelException` itself: the exception says whether a later attempt can succeed |
| The usage is on the response | `response.GetGatewayUsage()` after a whole response; on the last update of a stream |
| Options are not changed | The `ChatOptions` a caller passes are cloned before the gateway applies defaults |
| Tools pass through | Tool declarations and tool calls are forwarded untouched. The function-invoking client belongs above the gateway |

| Prism-Agents changes | Detail |
|---|---|
| Not built | Its provider packages, its retry and fallback decorators, its usage metering, its price table, its tokenizers package, its usage ledger, its quotas for tokens and cost, and its suite for models |
| Kept | `StepJournalChatClient`, `ContextStrategyChatClient`, `BudgetChatClient`, the mapping of `ModelException` to the reason a run ends, and the quota for concurrent runs |
| Supplied to the gateway | Its outbound guard as `IEndpointGuard`, its redactor as `IRedactor`, its secret provider as `ISecretProvider`, its audit store as `IGatewayAuditSink`, its authoriser as `IGatewayAuthorizer`. One class of a host can implement the interface of both components |
| Forgetting | Deleting a session, a run or a user's data calls `IUsageLedger.RemoveTagsAsync` |
| Testing | Its testing package builds on `PrismAI.Gateway.Testing` |
| The architecture rule | A test fails the build when a type of Prism-Agents makes an `IChatClient` other than by wrapping one from `IModelGateway` |

## 8. Prism-RAG

Prism-RAG obtains its chat, embedding and reranking models from the gateway. It keeps the provider instances of a workspace, its default models and its playground, and supplies them through `IConnectionSource`. Its own gateway is removed after one release that offers both (GW-ADP-2).

```csharp
// the adapter that keeps Prism-RAG's call sites unchanged
internal sealed class GatewayModelResolver(IModelGateway gateway, IWorkspaceContext workspace) : IModelResolver
{
    public ValueTask<IChatClient> GetChatClientAsync(ModelRef? model, ModelUse use, CancellationToken ct) =>
        gateway.GetChatClientAsync(new ModelRequest
        {
            Tenant = workspace.Id.ToString(),
            Target = model is null ? new ModelTarget.Default(ModelKind.Chat) : Translate(model.Value),
            Requires = Translate(use.Requires),
            Use = new Prism.Gateway.ModelUse(use.Feature) { Lane = Translate(use.Lane), Tags = new() { ResourceId = use.ResourceId, UserId = workspace.User } }
        }, ct);
}

// the source of connections
internal sealed class WorkspaceConnectionSource(/* Prism-RAG's own stores */) : IConnectionSource { /* provider_instances, instance_models, default_models, model_groups */ }
```

| What Prism-RAG has | How the gateway sees it |
|---|---|
| A provider instance of a workspace | A `ConnectionDefinition` of origin `Host`, named by the instance. Its `Version` is the instance's credential version and update time |
| An enabled model of an instance | A `ModelDescriptor` from `ListModelsAsync` |
| A default model for a capability | `FindDefaultAsync` for the kind |
| A model group | A route, from `FindRouteAsync` |
| A workspace | The tenant, as the suite contract says |
| The secret reference of an instance | A `SecretReference` that Prism-RAG's secret store resolves, registered as `ISecretProvider` |

| Step | Release | Change |
|---|---|---|
| 1 | The release after 1.0 | `GatewayModelResolver` and `WorkspaceConnectionSource` are added behind a setting. Both paths exist, and the old one is the default. The suites of Prism-RAG run on both |
| 2 | The same release | Ingestion uses the background lane, as it does today. Usage goes to the gateway's ledger, and Prism-RAG's usage screens read `IUsageReader` |
| 3 | The following release | The gateway is the default and the only path. The module's pipeline, resolver and plugins are removed. Its tables for instances, models, defaults and groups stay |

The static workspace scope of Prism-RAG's resolver ends at the adapter: the gateway is always given the tenant as an argument.

## 9. Prism AI Workflow

The model node of Prism AI Workflow obtains its client from the gateway. Its own pricing is frozen and then removed (GW-ADP-3).

| Change | Detail |
|---|---|
| The model node | Takes an `IModelGateway`, and asks for a client with the instance's tenant, the feature `workflow.node`, and the instance and node as tags. A workflow that was configured with a provider and a key is given a connection of that name |
| Pricing | The node's price table receives no new entry from the release that adopts the gateway. Cost on a node's record is read from `ModelCallUsage`. The table is removed one release later |
| No gateway registered | The node fails at start-up with an error that says to call `AddPrismGateway`. There is no built-in path to a provider |
| The architecture rule | A test fails the build when the workflow packages make a model client other than through `IModelGateway` |

## 10. The order of the work

| # | Step | Needs | Gives |
|---|---|---|---|
| 1 | Prism-RAG releases 1.0 | — | The code to extract, and the frozen kits |
| 2 | Abstractions and the testing package | 1 | Contracts that Prism-Agents can compile against, and the scripted model |
| 3 | The pipeline and the client cache, moved and widened | 2 | Chat and embeddings through a scripted provider |
| 4 | The three provider packages, at parity | 3 | `TCK-MODEL-CHAT` and `TCK-MODEL-EMBED` passed as in Prism-RAG |
| 5 | Retry as a decorator; fallback over routes; the deadline | 3 | Resilience |
| 6 | Usage, prices, the recorder, the in-memory stores | 3 | Usage with each response |
| 7 | The PostgreSQL stores, quotas, tenant settings | 6 | The ledger; `TCK-GATEWAY-STORE` and `TCK-GATEWAY-TENANCY` |
| 8 | Management, authorisation, audit, the tool | 7 | Operable |
| 9 | Prism-Agents builds on it | 2 for compiling, 4 to 6 for running | Release criterion 4 of the requirements |
| 10 | The server package | 8 | Optional |
| 11 | Prism-RAG adopts it, in two releases | 8 | Section 8 |
| 12 | Prism AI Workflow adopts it | 6 | Section 9 |

Steps 2 to 4 are the critical path for Prism-Agents, whose plan names a released gateway as a prerequisite of its first phases. A suite release names one version of the gateway, and all three products build and pass against it (GW-ADP-4).

## 11. What the suite's documents must change

The suite's documents were written for three products. They are the owner's, and this design does not change them.

| Document | What it says now | What has to change |
|---|---|---|
| The [suite architecture](../../docs/architecture/prism-suite-architecture.md) | Three products, and no fourth. Model access belongs to Prism-RAG until Prism-Agents takes it | Prism Gateway is a fourth component, beneath the other three. It owns model access, usage and cost. The table of owners, the figures and the Minimal profile gain it |
| The [simplification plan](../../docs/design-changes/prism-suite-simplification-plan.md) | Its items give the model gateway to Prism-Agents | The items that move the gateway point at Prism Gateway. The order of the plan gains the steps of section 10 |
| The suite contract | Names, attributes and error shapes for three products | Gains `prism_gateway`, `prism.gateway.*`, `Prism:Gateway:` and the `model.*`, `quota.*` and `gateway.*` codes |
| Prism-Agents' requirements and design | Revised for decision D14 in its requirements. Several design documents still describe a gateway of its own in places | They are brought into line with [Prism-Agents 05](../../Prism-Agents/design/05-model-gateway.md) |
| Prism-RAG's design and plan | Describe its own gateway | A decision record for adoption, and work packages for section 8, after its release 1.0 |
| Prism AI Workflow's documents | Describe a model node with its own pricing | Section 9 |

## 12. Risks

| Risk | Consequence | Mitigation |
|---|---|---|
| Prism-RAG's release 1.0 slips | The extraction cannot start from released code | Steps 2 and 3 can start from a tagged pre-release, with parity repeated at the release |
| The internal pipeline types depend on more of Prism-RAG than was read | A part marked as moved has to be rewritten | An extraction spike for each part before the work is sized, with its result in the extraction record |
| The gateway becomes a release that blocks three products | A defect holds all three | A small public surface, semantic versioning, and the conformance suites as the contract between releases |
| Two paths in Prism-RAG for a release | Divergent behaviour between them | Both run the same suites in the pipeline, and the old path receives no feature |
| A consumer keeps a private path to a model | Usage is missed and policy is bypassed | The architecture rule in each product (section 7.14 of the requirements) |
