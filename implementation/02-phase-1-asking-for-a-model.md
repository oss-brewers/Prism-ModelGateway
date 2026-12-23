# Phase 1 — Asking for a model

> **Revised 2026-12-23:** WP-1.8, what is retried ([STATUS.md](STATUS.md), section 4).

**Goal.** The engine, complete against scripted providers: a request is resolved to a client through connections, the catalogue and routes; the chat, embedding and reranking pipelines are built and cached; a call streams, takes its parameters, is retried at one level, falls back over a route, honours its deadline and its rate limits. Usage is counted in phase 3 and real providers arrive in phase 2: this phase leaves a seam for each.

**Milestone.** M1 — A call through the pipeline.

**Effort.** 14 engineer-weeks in 13 work packages.

**Entry criteria.** Work packages 0.3, 0.4 and 0.6 are complete. Work package 0.7 has delivered the extraction record for the decorators, the builders and the client cache.

**Exit criteria.**

1. A chat call, a streamed chat call, an embedding call and a reranking call each pass from `IModelGateway` to a scripted provider and back, with the decorators in the order of [design 02](../design/02-call-pipeline.md), sections 1, 9 and 10.
2. Every refusal of resolution is reached by a test, and is an exception from the request for a client, before any provider is called.
3. Every row of the retry table and of the fallback table of design 02 is a passing test, and no test waits in real time.
4. Two tenants that use the same connection and model hold two provider clients, two sets of buckets and two cache entries.
5. `GetChatClientAsync` with warm caches performs no I/O and stays within the budget of design 02, section 13.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 1.1 | The provider interface, connections and their sources | M | 0.3 |
| 1.2 | The catalogue and descriptors | M | 1.1 |
| 1.3 | Routes, defaults and resolution | M | 1.2 |
| 1.4 | The client cache and the transport | L | 1.3 |
| 1.5 | The chat pipeline: order, context and streaming | L | 1.4, 0.7 |
| 1.6 | Parameters | S | 1.5 |
| 1.7 | Capability checks | S | 1.5 |
| 1.8 | Retry and timeouts | L | 1.5 |
| 1.9 | Fallback and the deadline | M | 1.8 |
| 1.10 | Rate limiting and lanes | M | 1.5 |
| 1.11 | The embedding pipeline | M | 1.8, 1.10 |
| 1.12 | Reranking | S | 1.8 |
| 1.13 | Token counting | S | 1.2 |

---

### WP-1.1 — The provider interface, connections and their sources

**Requirements:** GW-PRV-3, GW-PRV-4, GW-PRV-5; design 03 §1, §2 · **Depends on:** WP-0.3 · **Size:** M

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Providers`, `Prism.Gateway.Hosting`), `src/Prism.Gateway` (`Prism.Gateway.Connections`)

| Type | Responsibility |
|---|---|
| `IModelProvider`, `IChatModelProvider`, `IEmbeddingModelProvider`, `IRerankModelProvider` | The provider interfaces of design 03 §1, with `ConnectionContext`, `ConnectionSchema` and `ConnectionSetting`. `AddModelProvider<T>()` registers one |
| `ConnectionDefinition`, `ConnectionOrigin` | A connection: name, provider, endpoint, settings, a `SecretReference`, `AllowInsecureTransport`, parameters, retry policy, origin and `Version` |
| `IConnectionSource` | The host's own source of connections, models, routes and defaults (GW-PRV-5). `UseConnectionSource<T>` registers it |
| `ConfigurationConnectionSource` | Connections of `Prism:Gateway:Connections:<name>`, with the keys of design 03 §2 |
| `ConnectionResolver` | Looks a name up in the order tenant, host, deployment. An entry of a tenant with no provider is an overlay: it gives the deployment's connection of that name the tenant's credential (GW-PRV-4). The tenant's settings come through a seam that phase 4 fills; until then a test supplies them |
| `ConnectionValidator` | At start-up and when settings are written: the provider is registered, the settings fit its schema, a credential is named where required, the endpoint uses `https` unless the connection allows otherwise |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `ConnectionDefinitionTests` | Unit | a connection binds from configuration with each key · the provider defaults to the connection's name · two connections to one provider differ in endpoint and credential · a model reference names a connection, not a vendor · each validation failure names the key and the fix |
| `ConnectionPrecedenceTests` | Unit | a tenant's connection wins over the host's and the deployment's · an overlay keeps the deployment's endpoint and settings and takes the tenant's credential · a tenant's own endpoint is refused when tenant connections are off · an unknown name is `connection.unknown` |
| `ConnectionSourceTests` | Component | a host's source supplies connections, models, a route and a default · its answers are cached for the settings expiry · a changed `Version` is seen as a new connection · a source that throws refuses the request with `gateway.unavailable` |

**Coverage:** core thresholds · **Verify:** `test-unit`, `test-component`

**Done when:** a connection can come from any of the three sources, and the precedence is the one the design states.

---

### WP-1.2 — The catalogue and descriptors

**Requirements:** GW-CAT-1, GW-CAT-2, GW-CAT-3, GW-CAT-5; design 03 §5 · **Depends on:** WP-1.1 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Catalogue`)

| Type | Responsibility |
|---|---|
| `ModelCatalogue` | `IModelCatalogue`: `DescribeAsync`, `ListModelsAsync`, and the seams for `ResolveAsync` (WP-1.3), `GetTokenCounter` (WP-1.13) and `EstimateCost` (WP-3.2) |
| `DescriptorMerger` | Merges the four sources field by field, a higher one winning: the operator's `Prism:Gateway:Catalogue:<connection>/<model>`, the host's source, the provider's own description, the table that ships with the provider package (GW-CAT-2) |
| `ProviderDescriptionCache` | Caches a provider's own description for 10 minutes for each connection and model |
| `CatalogueOptions` | The catalogue's corrections, read through `IOptionsMonitor` so that a change applies without a restart |
| Unknown models | A model that no source describes is refused with `model.unknown`. Nothing is guessed |

Extraction: starts from Prism-RAG's model discovery with its 10-minute cache and its presets files.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `ModelDescriptorTests` | Unit | a descriptor carries kind, capabilities, context window, output limit, embedding dimensions and tokenizer · capabilities bind from their names · an invalid entry fails validation with its key |
| `CatalogueSourcesTests` | Unit | each source alone · the operator's entry wins field by field · a shipped table matches by exact name and by the name without its date suffix · a model with no source is `model.unknown` · a correction applies without a restart |
| `CatalogueTests` | Component | `DescribeAsync` before any call · `ListModelsAsync` returns only what the tenant is permitted · an unknown model and one that is not permitted are indistinguishable by listing · a provider's description is asked for once in 10 minutes |

**Coverage:** core thresholds · **Verify:** `test-unit`, `test-component`

**Done when:** a consumer can ask what a model can do before using it, and the answer is the same one the pipeline will check.

---

### WP-1.3 — Routes, defaults and resolution

**Requirements:** GW-API-1, GW-API-10, GW-API-11; design 03 §3, §7 · **Depends on:** WP-1.2 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Resolution`)

| Type | Responsibility |
|---|---|
| `RouteResolver` | A target to a `ResolvedRoute`: a model is a route of one; a route name is looked up in the tenant's settings, the host's source, then `Prism:Gateway:Routes:<name>`; a default in the tenant's settings, the host's source, then `Prism:Gateway:Defaults:<Kind>`. `ModelRequest.Fallbacks` are appended, and a duplicate keeps its first position |
| Route rules | One kind for every model; at most 5 models; no nesting; exactly one model for embeddings, and an embedding request with fallbacks is an `ArgumentException` |
| `ModelGateway` | `IModelGateway`: steps 1 to 6 of design 03 §3 for the three kinds. Steps 5 and 6 call the cache of WP-1.4 and the pipeline builders of WP-1.5 |
| `PolicyCheck` | Step 4: each model is among the tenant's permitted connections and models, has the kind asked for, and declares what `Requires` names. A fallback is checked as strictly as the target |
| `ResolvedRouteCache` | Caches a resolved route for a tenant, a target and a settings version, so that the usual request is a lookup |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `ModelGatewayResolutionTests` | Component | each step of design 03 §3 · each refusal with its code, thrown from the request for a client and before any provider call · an empty tenant is refused · the three kinds follow the same steps · a second request for the same target performs no lookup beyond the caches |
| `RouteResolutionTests` | Unit | a route of the tenant, the host and the deployment, in that order · request fallbacks are appended in order · a duplicate keeps its first position · mixed kinds, more than 5 models and a nested route are invalid configuration · a fallback that is not permitted refuses the request · `route.unknown` |
| `DefaultModelTests` | Unit | a default for each kind from each source · a default that names a route · no default is `model.unknown` with a message that names the kind |

**Coverage:** core thresholds · **Verify:** `test-unit`, `test-component`

**Done when:** exit criterion 2 holds; one service resolves a model, a route or a default to a client.

---

### WP-1.4 — The client cache and the transport

**Requirements:** GW-API-4, GW-TEN-3, GW-SEC-2, GW-SEC-4; design 03 §4; design 06 §6, §8 · **Depends on:** WP-1.3 · **Size:** L

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Pipeline`, `Prism.Gateway.Net`), `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Hosting`)

| Type | Responsibility |
|---|---|
| `ModelClientKey`, `ModelClientCache` | The cache of design 03 §4. The key always holds the tenant (GW-TEN-3). One build for a key at a time; a failed build is not cached; an entry is disposed once the calls that hold it have ended |
| Expiry | By the credential's age, `Prism:Gateway:Secrets:MaxAge` (5 minutes); by idleness, `Prism:Gateway:Tenancy:ClientIdleExpiry` (30 minutes); by count, `MaxCachedClients` (10,000). A `ModelAuthenticationException` removes the entry at once. A new settings version or connection version removes older entries |
| `ISecretProvider`, `SecretReference`, `SecretValue`, `ConfigurationSecretProvider` | The host interface of design 06 §6 and its default over configuration. A secret is fetched when an entry is built, for the tenant, and never before (GW-SEC-2). `SecretValue` prints as `***` |
| `GatewayTransport` | One `SocketsHttpHandler` for each endpoint in the process, with no credential: no limit on connections, a pooled lifetime of 5 minutes, a connect timeout of 10 seconds. TLS is required unless the connection sets `AllowInsecureTransport`, and certificate validation is never switched off (GW-SEC-4). The seam for the endpoint guard is filled by WP-5.1 |
| `prism.gateway.clients.cached` | The gauge of cache entries |

Extraction: starts from Prism-RAG's `ModelClientCache`, `ModelClientKey` and shared client. The key gains the tenant, the connection's version and the settings version.

**Tests** — `tests/Prism.Gateway.Tests`, `tests/Prism.Gateway.Benchmarks`, `tests/Prism.Gateway.SecurityTests`

| Test class | Tier | Cases |
|---|---|---|
| `ClientCacheTests` | Component | a second request reuses the entry · concurrent first requests build once · a failed build is retried by the next request · each kind of expiry · a stream in flight keeps its client after eviction · the provider's factory is called by the cache alone |
| `TenantClientIsolationTests` | Component | two tenants on one connection and model hold two clients and two entries · one tenant's eviction leaves the other's · no entry is reachable with another tenant's key |
| `SecretRotationTests` | Component | a rotated credential is used within the maximum age, with no restart · an unchanged version keeps the provider's client · a refused credential removes the entry, and the next request fetches again · no secret is fetched at start-up or for an unused connection |
| `TransportSecurityTests` | Security | an `http` endpoint is refused without the connection's setting · an invalid certificate is refused · no option disables validation · the handler holds no credential |
| `RequestCostBenchmark` | Perf | the time and the allocations of `GetChatClientAsync` with warm caches, against the budget of design 02 §13 |

**Coverage:** core thresholds · **Verify:** `test-component`, `test-security`, `bench`

**Done when:** exit criteria 4 and 5 hold; a consumer asks for a client at every call and never caches one.

---

### WP-1.5 — The chat pipeline: order, context and streaming

**Requirements:** GW-PLT-1, GW-API-6, GW-API-7, GW-RES-7; design 02 §1 to §3, §11 · **Depends on:** WP-1.4, WP-0.7 · **Size:** L

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `ChatPipelineBuilder` | Builds decorators 4 to 9 once for a cache entry, and decorators 1 to 3 around them for each request, in the order of design 02 §1. Optional decorators are left out when they have nothing to do |
| `ModelCallContext` | The context of one call: use, model, deadline, attempt, the wait for a rate limit. Carried in an `AsyncLocal` that the per-request decorator sets |
| `ModelMetadataChatClient` | Names the provider and the model where a provider's client does not. Raises `ModelResponseException` for a stream that ends with no finish reason after its first update (GW-RES-7) |
| `OpenTelemetryChatClient` wiring | The decorator of `Microsoft.Extensions.AI`, with the source `Prism.Gateway` and the content switch of the cache entry |
| Placeholders | `UsageMeteringChatClient` in its position, forwarding only, until WP-3.1; `QuotaChatClient` until WP-3.6; `RedactionChatClient` until WP-5.2 |
| The forwarding rule | Every decorator yields a streamed update before it does anything else with it. None collects a stream (GW-API-6) |

Extraction: starts from Prism-RAG's pipeline builders, selector and `ModelMetadataChatClient`. Its function-invoking client is not moved: the tool loop is the consumer's.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `ChatPipelineOrderTests` | Component | the decorators of a full pipeline are in the order of design 02 §1 · an optional decorator is absent when unused · decorators 4 to 9 are the same instances for two requests, and 1 to 3 are not |
| `StreamingForwardTests` | Component | each update leaves each decorator before the next arrives · a slow consumer applies back-pressure and nothing is buffered · the text of the updates equals the whole response · cancelling the consumer cancels the provider's stream |
| `TruncatedStreamTests` | Component | a stream that ends before its first update is `ModelUnavailableException` · one that ends after it with no finish reason is `ModelResponseException`, and is not silently completed |
| `ConsumerDecoratorTests` | Component | the client can be wrapped with `AsBuilder()` and with a function-invoking client · it runs in an Agent Framework agent and in plain code (GW-PLT-1) · one call in is at most one answer out · the caller's `ChatOptions` are not changed · tools pass through untouched · each guarantee of design 02 §11 |

**Coverage:** core thresholds · **Verify:** `test-component`, `test-parity`

**Done when:** exit criterion 1 holds for chat; the moved decorators pass the pipeline-order tests they passed in Prism-RAG before any is widened.

---

### WP-1.6 — Parameters

**Requirements:** GW-API-5; design 02 §4 · **Depends on:** WP-1.5 · **Size:** S

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `ModelParameters` | A default: temperature, nucleus sampling, the output limit, stop sequences, a seed, a reasoning effort, and `Additional` |
| `ParameterDefaults` | Applies defaults to a clone of the caller's `ChatOptions`: the model's (`Catalogue:<connection>/<model>:Parameters`) over the connection's, and a caller's value over both. A parameter the model does not read is dropped, as design 02 §4 says |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `ModelParameterTests` | Unit | each parameter reaches the provider · a caller's value wins over the model's, which wins over the connection's · `Additional` reaches `AdditionalProperties` · the caller's options object is not mutated · a reasoning effort on a model without reasoning is dropped |

**Coverage:** core thresholds · **Verify:** `test-unit`

**Done when:** a default can be set for a connection or a model without any change to a consumer's code.

---

### WP-1.7 — Capability checks

**Requirements:** GW-CAT-4; design 03 §6 · **Depends on:** WP-1.5 · **Size:** S

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Catalogue`)

| Type | Responsibility |
|---|---|
| `CallRequirements` | Reads what a call needs from its messages and options, by the table of design 03 §6: streaming, tools, parallel tool calls, structured output, image input, file input, prompt caching |
| `CapabilityCheck` | Compares with the model's descriptor before the call enters the pipeline of a model. A refusal is `ModelCapabilityException` with the model and the capability named. With fallbacks, a model that lacks the capability is skipped |
| Embedding dimensions | A request for a size the model does not produce is refused |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `CapabilityCheckTests` | Component | one case for each row of the table: refused before the provider is called · `Requires` on the request is checked when the client is asked for · a fallback that lacks the capability is skipped, and when none can serve the refusal names the first · nothing is emulated · an embedding size the model cannot produce is refused |

**Coverage:** core thresholds · **Verify:** `test-component`

**Done when:** no call that a model cannot serve reaches a provider.

---

### WP-1.8 — Retry and timeouts

**Requirements:** GW-RES-1, GW-RES-2, GW-RES-6; design 02 §5 · **Depends on:** WP-1.5 · **Size:** L

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `ModelRetryPolicy` | `MaxAttempts` 4, `BaseDelay` 1 s, `MaxDelay` 30 s, `AttemptTimeout` 120 s, `TotalTimeout` 180 s; from `Prism:Gateway:Retry`, or a connection's own |
| `RetryChatClient` | Retries `ModelThrottledException`, `ModelTimeoutException` and `ModelUnavailableException` only, as design 02 §5.1 lists; a gateway refusal or a quota says `Retryable` to the consumer, not to this decorator. It retries with exponential backoff and full jitter, honouring `RetryAfter`. Times one attempt out by cancellation and turns that into `ModelTimeoutException`. A stream is retried only before its first update. Never goes beyond the total timeout or the deadline |
| `RetryEmbeddingGenerator`, `RetryReranker` | The same policy for the other kinds |
| One level | The only code in the gateway that retries a model call. Provider packages switch their SDK's retries off (WP-2.1) |
| Telemetry | Counts `prism.gateway.model.retries` and `prism.gateway.model.errors`, and adds a retry event to the span |

This part is rewritten, not moved: Prism-RAG retries in an HTTP handler beneath the SDK (design 08 §3). Its defaults are kept.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `RetryChatClientTests` | Unit | each retryable error is retried and each other is not · delays grow exponentially within the jitter bounds (property test) · `RetryAfter` is honoured, up to the maximum delay · attempts stop at the maximum · a stream is retried before its first update and never after · the caller's cancellation is not retried |
| `TimeoutTests` | Unit | an attempt past its timeout is cancelled and reported as `ModelTimeoutException` · the total timeout ends the retries · both apply by default with no configuration · a connection's own policy overrides the deployment's |
| `RetryLevelTests` | Component | with a provider that fails once, the provider is called twice and the consumer's decorator sees one call · an exhausted retry surfaces one exception with `Retryable` set as the last error had it |

**Coverage:** core thresholds; mutation score at least 70% · **Verify:** `test-unit`, `test-component`, `mutation`

**Done when:** every row of the retry table of design 02 §5 is a test, and none waits in real time.

---

### WP-1.9 — Fallback and the deadline

**Requirements:** GW-RES-3, GW-API-8; design 02 §6, §7 · **Depends on:** WP-1.8 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `FallbackChatClient` | Present only when the resolved route has more than one model. Tries the next model when the one before failed after its retries with a failure that may pass. Never after the first update of a stream, never after a refused credential or an invalid request. Records the models it left in `ModelCallUsage.FailedOver` |
| `Deadline` | `ModelRequest.Deadline` bounds every retry, every wait for a rate limit and every fallback. A call that cannot start before the deadline fails with `ModelTimeoutException` without calling a provider |
| Telemetry | Counts `prism.gateway.model.fallbacks`, and adds a fallback event to the span |

Extraction: starts from Prism-RAG's `ModelGroupFailoverChatClient`, which becomes a client over a `ResolvedRoute`.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `FallbackChatClientTests` | Component | each row of the fallback table of design 02 §6 · the order is the route's, then the request's · no fallback after the first streamed update · none after `model.auth_failed` or `model.bad_request` · the response names the model that answered and those that were left · when every model fails, the last error surfaces |
| `DeadlineTests` | Component | a retry that would end after the deadline is not started · a wait for a rate limit is cut at the deadline · a fallback is not started after it · a deadline in the past fails at once, with no provider call · with no deadline the timeouts alone apply |

**Coverage:** core thresholds; mutation score at least 70% · **Verify:** `test-component`, `test-parity`, `mutation`

**Done when:** exit criterion 3 holds; nothing the gateway does for a call ends after the caller's deadline.

---

### WP-1.10 — Rate limiting and lanes

**Requirements:** GW-RES-5; design 02 §8 · **Depends on:** WP-1.5 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.RateLimiting`)

| Type | Responsibility |
|---|---|
| `TokenBucket`, `RateLimitBuckets` | Two balances, requests and tokens a minute, for one tenant on one connection. Kept in the process, and found again by a pipeline that is rebuilt |
| `RateLimitingChatClient` | Reserves one request and an estimate of the tokens before an attempt, then reconciles with the reported usage. Interactive: a call that would wait longer than `Prism:Gateway:RateLimits:InteractiveMaxWait` (2 s) fails with `ModelThrottledException` and a retry time. Background: it waits, within the deadline |
| Configuration | `Prism:Gateway:RateLimits:Connections:<connection>`, narrowed by a tenant's settings. No limit configured means no decorator |
| Telemetry | `prism.gateway.ratelimit.waits` and `prism.gateway.ratelimit.refusals` |

Extraction: starts from Prism-RAG's token bucket, budget registry and `RateLimitingChatClient`, keyed by tenant and connection where they were keyed by provider instance.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `RateLimitingChatClientTests` | Component | a call within the limit passes with no wait · an interactive call that would wait too long is refused with a retry time · a background call waits and then runs · the estimate is replaced by the reported usage · a bucket never goes below what the arithmetic allows (property test) · two tenants have separate buckets · the lane of the request is the lane applied |

**Coverage:** core thresholds; mutation score at least 70% · **Verify:** `test-component`, `test-parity`, `mutation`

**Done when:** a tenant at its limit delays or refuses its own calls only.

---

### WP-1.11 — The embedding pipeline

**Requirements:** GW-PRV-9, GW-RES-4; design 02 §9 · **Depends on:** WP-1.8, WP-1.10 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `EmbeddingPipelineBuilder` | The order of design 02 §9: quota, usage metering, retry, telemetry, model metadata, rate limiting, batching, the provider's generator. No fallback and no redaction |
| `BatchingEmbeddingGenerator` | Splits the inputs of one request into requests of at most `MaxInputs` (128) inputs and `MaxTokens` (100,000) tokens, runs up to `Concurrency` (4) batches at a time, and joins the vectors in the order of the inputs. An empty input list makes no request |
| `ModelMetadataEmbeddingGenerator`, `RateLimitingEmbeddingGenerator` | The counterparts of the chat decorators |
| No fallback | An embedding route has one model (WP-1.3). The pipeline has no fallback decorator at all (GW-RES-4) |

Extraction: starts from Prism-RAG's `BatchingEmbeddingGenerator` and embedding pipeline builder.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `BatchingEmbeddingGeneratorTests` | Unit | 1, 128, 129 and 1,000 inputs · the token limit splits before the input limit where it binds · one oversized input is sent alone · order is kept across concurrent batches · a failed batch fails the request · usage is the sum of the batches |
| `EmbeddingNoFallbackTests` | Component | the pipeline holds no fallback decorator · a request with fallbacks is refused · a route with two embedding models is invalid configuration · a failed embedding call surfaces its error and tries no other model |

**Coverage:** core thresholds · **Verify:** `test-unit`, `test-component`, `test-parity`

**Done when:** exit criterion 1 holds for embeddings.

---

### WP-1.12 — Reranking

**Requirements:** GW-PRV-11; design 02 §10 · **Depends on:** WP-1.8 · **Size:** S

**Code** — `src/Prism.Gateway.Abstractions`, `src/Prism.Gateway` (`Prism.Gateway.Pipeline`)

| Type | Responsibility |
|---|---|
| `IReranker`, `RerankResponse`, `RerankResult` | The gateway's own interface, since `Microsoft.Extensions.AI` has none (design 02 §10) |
| `RerankPipelineBuilder` | Quota, usage metering, retry, rate limiting, the provider's reranker |
| `IModelGateway.GetRerankerAsync` | The same resolution as the other kinds |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `RerankPipelineTests` | Component | a reranker is obtained for a model of kind `Rerank` · results come best first, at most `topN` · a transient failure is retried · a model of another kind is refused · the response carries the gateway's usage once WP-3.1 is in |

**Coverage:** core thresholds · **Verify:** `test-component`

**Done when:** a reranking model can be obtained through the gateway with the same policy as other models. No provider package of version 1.0 offers one: the suite `TCK-MODEL-RERANK` of WP-2.2 is run on the scripted provider.

---

### WP-1.13 — Token counting

**Requirements:** GW-CAT-6; design 03 §8 · **Depends on:** WP-1.2 · **Size:** S

**Code** — `src/Prism.Gateway.Abstractions`, `src/Prism.Gateway` (`Prism.Gateway.Tokens`), `src/Prism.Gateway.Tokenizers`

| Type | Responsibility |
|---|---|
| `ITokenCounter` | `IsApproximate`, `Count(string)`, `Count(messages, options)` |
| `ApproximateTokenCounter` | The rule of design 03 §8. Says that it is approximate. Needs no data file |
| `IModelCatalogue.GetTokenCounter` | The exact counter for the descriptor's `TokenizerId` where one is registered, and the approximate one otherwise |
| `AddTokenizers` | The optional package: exact counters over `Microsoft.ML.Tokenizers` |

Extraction: starts from Prism-RAG's token counters. `Truncate` and `Split` stay there.

**Tests** — `tests/Prism.Gateway.Tests`, `tests/Prism.Gateway.Tokenizers.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `TokenCounterTests` | Unit | the approximate count of text, messages and tool declarations follows its rule and reports `IsApproximate` · an exact counter matches reference counts for sample texts · an unknown tokenizer identifier falls to the approximate counter · a host's counter for an identifier is used · the core works with the tokenizers package absent |

**Coverage:** core thresholds · **Verify:** `test-unit`

**Done when:** the rate limiter, the batching generator and a consumer can each count tokens for a model.
