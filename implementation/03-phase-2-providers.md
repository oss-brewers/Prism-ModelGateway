# Phase 2 — Providers

> **Revised 2026-12-23** for the deviations of WP-2.1, WP-2.3 and WP-2.7 ([STATUS.md](STATUS.md), section 4): the conformance endpoint is an `HttpMessageHandler`; the error-mapping helpers are in the abstractions; the cut-off stream check is in their base; the Anthropic SDK sends no temperature or seed; the sample uses project references.

**Goal.** Real models. The conformance package with its suites for chat, embedding and reranking models; the three provider packages of version 1.0, moved from Prism-RAG and proved at parity before anything is added; the mapping of each provider's failures to the gateway's errors; the check of a connection; and a sample that proves a third party can add a provider.

**Milestone.** M2 — Three providers, proved.

**Effort.** 8 engineer-weeks in 7 work packages.

**Entry criteria.** Work packages 1.4, 1.5 and 1.8 are complete. Work package 0.7 has frozen the two kits of Prism-RAG and delivered the extraction record for the provider plugins.

**Exit criteria.**

1. `TCK-MODEL-CHAT` passes for Anthropic, OpenAI, a compatible endpoint (plain and with quirks) and Ollama; `TCK-MODEL-EMBED` passes for OpenAI, a compatible endpoint and Ollama.
2. Each provider package passes the kit it passed in Prism-RAG, frozen and unchanged (`ExtractionParityTests`).
3. No exception of an SDK escapes a provider package, and no SDK retries: both are cases of the suite.
4. `ConformanceKitSelfTests` proves that each suite fails a deliberately broken provider.
5. A provider written outside the solution, against the published packages only, passes the chat suite.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 2.1 | The conformance package and the chat suite | L | 1.5, 1.8 |
| 2.2 | The embedding and reranking suites | M | 2.1, 1.11, 1.12 |
| 2.3 | The Anthropic provider | M | 2.1, 0.7 |
| 2.4 | The OpenAI provider and compatible endpoints | L | 2.2, 0.7 |
| 2.5 | The Ollama provider | M | 2.2, 0.7 |
| 2.6 | The connection check | S | 2.3 |
| 2.7 | A third party's provider | S | 2.1 |

---

### WP-2.1 — The conformance package and the chat suite

**Requirements:** GW-EXT-4, GW-PRV-6, GW-PRV-7; design 10 §7, §7.1; design 03 §1, §10 · **Depends on:** WP-1.5, WP-1.8 · **Size:** L

**Code** — `src/Prism.Gateway.Conformance` (`Prism.Gateway.Conformance`)

| Type | Responsibility |
|---|---|
| `ConformanceEndpoint` | A scripted HTTP endpoint: an `HttpMessageHandler` given to the provider as its transport, with no socket, which sees every request and speaks each supported provider's wire protocol well enough to produce every response and failure on demand: statuses, retry-after headers, slow answers, streams that break. `Live` points the same cases at a real model |
| `ChatModelConformance` (`TCK-MODEL-CHAT`) | The abstract test class of design 10 §7.1. An implementer derives it and supplies `CreateProvider()`. The groups: a whole response, a stream, tools, structured output, inputs, parameters, errors, a broken stream, retries are off, the transport, cancellation, concurrency, usage in one form, reasoning. Cases are selected by the model's declared capabilities |
| `ProviderErrorMap` | In the abstractions (`Prism.Gateway.Providers`), since a provider package references only the abstractions and its SDK. A helper for provider authors: a table from status and provider error type to a `ModelException`, with `RetryAfter` read from the headers, so that each package's mapping is data with a test for each row |
| `ErrorMappingChatClientBase` | In the abstractions too, with `FailedResponseObserver` for SDKs that hide the response's headers. The base of a provider's outermost decorator: catches every exception of the SDK, applies the map, keeps the provider's request identifier, raises `ModelResponseException` for a stream cut off after its first update, and lets the caller's cancellation pass |
| The package as a product | A README, and a sample test project for each suite. It references the testing package and the test framework's extensibility package only |

Extraction: the cases of Prism-RAG's `TCK-MODEL-CHAT` are kept unchanged in this suite. The cases marked *new* in design 10 §7.1 are added in separate test methods, so that parity can still be read.

**Tests** — `tests/Prism.Gateway.Conformance.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `TCK-MODEL-CHAT` on `ScriptedModelProvider` | Conformance | the whole suite against the scripted provider |
| `ConformanceKitSelfTests` | Conformance | the suite fails a provider that lets an SDK exception escape · one that retries · one that ignores the transport · one that reports cache counts outside the input count · one that completes a broken stream silently |
| `ErrorMappingTests` | Unit | `ProviderErrorMap` maps each row of design 03 §10 to its exception, code and `Retryable` value · `RetryAfter` from each header form · an unknown failure is `ModelUnavailableException` with the SDK's exception inside · the message holds no credential and no prompt |
| `SdkRetryDisabledTests` | Conformance | one failed request to the endpoint is one request received, for each provider package (each package adds its case) |

**Coverage:** adapter thresholds · **Verify:** `test-conformance`

**Done when:** exit criterion 4 holds for the chat suite; a provider author needs one derived class to run it.

---

### WP-2.2 — The embedding and reranking suites

**Requirements:** GW-PRV-10; design 10 §7.2, §7.3 · **Depends on:** WP-2.1, WP-1.11, WP-1.12 · **Size:** M

**Code** — `src/Prism.Gateway.Conformance`

| Type | Responsibility |
|---|---|
| `EmbeddingModelConformance` (`TCK-MODEL-EMBED`) | Vectors, batches of 1, 128 and 1,000 inputs, dimensions, errors, retries off, the transport, cancellation |
| `RerankModelConformance` (`TCK-MODEL-RERANK`) | Results best first, indexes, `topN`, usage, errors, retries off, cancellation |
| The conformance matrix | A nightly job that runs every suite for every provider package against the scripted endpoint, and against Ollama's reference models (GW-PRV-10) |

Extraction: the cases of Prism-RAG's `TCK-MODEL-EMBED` are kept unchanged.

**Tests** — `tests/Prism.Gateway.Conformance.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `TCK-MODEL-EMBED` on `ScriptedModelProvider` | Conformance | the whole suite |
| `TCK-MODEL-RERANK` on `ScriptedModelProvider` | Conformance | the whole suite, which is the only run of it in version 1.0 |
| `ConformanceKitSelfTests` | Conformance | the embedding suite fails a generator that returns vectors out of order, and one of the wrong size · the reranking suite fails a reranker whose scores rise (adds to WP-2.1) |

**Coverage:** adapter thresholds · **Verify:** `test-conformance`

**Done when:** each kind of model has a published suite, and the matrix job exists.

---

### WP-2.3 — The Anthropic provider

**Requirements:** GW-PRV-1, GW-RES-8; design 03 §9, §10 · **Depends on:** WP-2.1, WP-0.7 · **Size:** M

**Code** — `src/Prism.Gateway.Providers.Anthropic` (`Prism.Gateway.Providers.Anthropic`)

| Type | Responsibility |
|---|---|
| `AnthropicModelProvider` | An `IChatModelProvider` with the identifier `anthropic`. Its schema: `Version`, `Beta`; a credential is required. The SDK (13.13.0) has no temperature or seed parameter and sends the key as `Authorization: Bearer`; its suite narrows the parameter case with `ParametersOnTheWire` |
| `AddAnthropic` | Registers the provider, and a connection named `anthropic` unless one is named |
| The client | The SDK's `IChatClient` under the package's error-mapping decorator, built on the transport it is given, with the SDK's retries at zero and its timeout infinite. The key is set for each request and is held nowhere else |
| The shipped table | Descriptors of the vendor's published models: capabilities, context window, output limit, tokenizer |
| Usage | Cache reads and cache writes are reported as parts of the input count, and reasoning as a part of the output count (GW-RES-8) |
| The error table | The rows of design 03 §10 for this vendor, including its "overloaded" answer as throttled |

Extraction: starts from Prism-RAG's Anthropic plugin and its error-mapping client.

**Tests** — `tests/Prism.Gateway.Providers.Anthropic.Tests`, `tests/Prism.Gateway.ParityTests`

| Test class | Tier | Cases |
|---|---|---|
| `AnthropicChatConformance` (`TCK-MODEL-CHAT`) | Conformance | the suite against the scripted endpoint; against a live model in the Live tier |
| `ExtractionParityTests` | Conformance | the frozen kit of Prism-RAG on this package |
| `PromptCacheUsageTests` | Unit | cached input tokens and cache-write tokens reach `ModelCallUsage` · they are parts of the input count, not additions to it · a model that does not declare prompt caching reports none |
| `AnthropicProviderTests` | Unit | the schema · a missing key fails validation · each shipped descriptor is well-formed · probe case P9: the SDK accepts a transport and zero retries |

**Coverage:** adapter thresholds · **Verify:** `test-unit`, `test-conformance`, `test-parity`

**Done when:** exit criteria 1 and 2 hold for Anthropic.

---

### WP-2.4 — The OpenAI provider and compatible endpoints

**Requirements:** GW-PRV-1, GW-PRV-9; design 03 §9, §10 · **Depends on:** WP-2.2, WP-0.7 · **Size:** L

**Code** — `src/Prism.Gateway.Providers.OpenAI` (`Prism.Gateway.Providers.OpenAI`)

| Type | Responsibility |
|---|---|
| `OpenAIModelProvider` | Chat and embeddings, with the identifier `openai`. Its schema: `Organization`, `Project` |
| `OpenAICompatibleModelProvider` | The identifier `openai-compatible`. A connection must name its endpoint. A credential is optional. Its models are described by the operator's catalogue |
| `AddOpenAI`, `AddOpenAICompatible(name)` | Registration |
| `QuirksChatClient` | The declared differences of design 03 §9: `NoTools`, `NoJsonSchema`, `NoUsageInStream`, `ReasoningTag`. A tag's text is delivered as reasoning content and left out of the answer |
| `OpenAIEmbeddingGenerator` | Embeddings, with the dimensions option where the model can shorten |
| The shipped table and the error table | As for the other packages |

Extraction: starts from Prism-RAG's OpenAI and OpenAI-compatible plugins and their common project. The two become one package. `CompatibleQuirks` becomes the `Quirks` settings.

**Tests** — `tests/Prism.Gateway.Providers.OpenAI.Tests`, `tests/Prism.Gateway.ParityTests`

| Test class | Tier | Cases |
|---|---|---|
| `OpenAIChatConformance`, `OpenAICompatibleChatConformance`, `OpenAICompatibleQuirksChatConformance` (`TCK-MODEL-CHAT`) | Conformance | the suite for the vendor, for a plain compatible endpoint, and for one with every quirk set |
| `OpenAIEmbeddingConformance`, `OpenAICompatibleEmbeddingConformance` (`TCK-MODEL-EMBED`) | Conformance | the embedding suite |
| `ExtractionParityTests` | Conformance | the frozen kits of Prism-RAG on this package |
| `QuirksChatClientTests` | Unit | each quirk alone · a reasoning tag split across two updates is still extracted · with `NoUsageInStream` the usage has no counts and is not zero |

**Coverage:** adapter thresholds · **Verify:** `test-unit`, `test-conformance`, `test-parity`

**Done when:** exit criteria 1 and 2 hold for OpenAI and for compatible endpoints.

---

### WP-2.5 — The Ollama provider

**Requirements:** GW-PRV-1, GW-PRV-10; design 03 §9 · **Depends on:** WP-2.2, WP-0.7 · **Size:** M

**Code** — `src/Prism.Gateway.Providers.Ollama` (`Prism.Gateway.Providers.Ollama`)

| Type | Responsibility |
|---|---|
| `OllamaModelProvider` | Chat and embeddings, with the identifier `ollama`. Its schema: `KeepAlive`, `NumCtx`. No credential by default. The default endpoint is local and plain, so the connection must set `AllowInsecureTransport` |
| `AddOllama` | Registration |
| `DescribeAsync` | The server's own description of a model: capabilities, context length, embedding size. This is the catalogue's third source |
| The clients | `OllamaSharp`'s client as chat client and embedding generator, under the error-mapping decorator |
| Reference models | The two models that the suites run against, pinned by digest in the integration test project (GW-PRV-10) |

Extraction: starts from Prism-RAG's Ollama plugin.

**Tests** — `tests/Prism.Gateway.Providers.Ollama.Tests`, `tests/Prism.Gateway.IntegrationTests`

| Test class | Tier | Cases |
|---|---|---|
| `OllamaChatConformance` (`TCK-MODEL-CHAT`), `OllamaEmbeddingConformance` (`TCK-MODEL-EMBED`) | Conformance | the suites against the scripted endpoint on every pull request, and against an Ollama container with the reference models nightly |
| `ExtractionParityTests` | Conformance | the frozen kits of Prism-RAG on this package |
| `OllamaProviderTests` | Unit | the server's description becomes a descriptor · a plain endpoint without the setting fails validation with the fix · a model the server does not have is `model.bad_request` with `model_not_found` |

**Coverage:** adapter thresholds · **Verify:** `test-unit`, `test-conformance -Integration`, `test-parity`

**Done when:** exit criteria 1 and 2 hold for Ollama; a developer with a local Ollama server has a working chat client with no key.

---

### WP-2.6 — The connection check

**Requirements:** GW-PRV-8; design 03 §11 · **Depends on:** WP-2.3 · **Size:** S

**Code** — `src/Prism.Gateway.Abstractions`, `src/Prism.Gateway`, each provider package

| Type | Responsibility |
|---|---|
| `ConnectionCheck` | `Reachable`, `Authenticated`, `ErrorCode`, `Detail`, `ModelsFound`, `Duration` |
| `IModelProvider.CheckAsync` in each package | The cheapest authenticated request: listing the models. No prompt, no tokens |
| `ConnectionChecker` | Runs the check as the tenant: the tenant's connection, credential, transport and endpoint guard. A timeout of 10 seconds, and no retry. A provider's failure is a result, not an exception. The management entry and its permission are WP-5.3 |

**Tests** — `tests/Prism.Gateway.Tests`, each provider's test project

| Test class | Tier | Cases |
|---|---|---|
| `ConnectionCheckTests` | Component | reachable and authenticated · reachable with a refused credential · unreachable · slow beyond the timeout · the detail holds no credential · the check uses the tenant's credential, not the deployment's · an unknown connection throws |

**Coverage:** core and adapter thresholds · **Verify:** `test-component`

**Done when:** an operator can learn whether a connection works without sending a prompt.

---

### WP-2.7 — A third party's provider

**Requirements:** GW-PRV-2; design 03 §1 · **Depends on:** WP-2.1 · **Size:** S

**Code** — `samples/ThirdPartyProvider`

| Item | Responsibility |
|---|---|
| The sample provider | A provider for a fictitious HTTP API, in a project that references `PrismAI.Gateway.Abstractions` and `PrismAI.Gateway.Conformance` by project reference, with the package reference to use against published packages shown in its README. Building it from the local feed is open until `pack-local` is wired to a feed |
| Its conformance test | One derived class of `ChatModelConformance` |
| The guide | "Writing a provider": the interface, the obligations of design 03 §1, the error map, the suite |

**Tests** — `tests/Prism.Gateway.SampleTests`

| Test class | Tier | Cases |
|---|---|---|
| `ThirdPartyProviderSampleTests` | Samples | the sample builds against packages only · it passes `TCK-MODEL-CHAT` · a host registers it with `AddModelProvider<T>()` and a call goes through the full pipeline · the core was not changed to admit it |

**Coverage:** n/a · **Verify:** `test-samples`

**Done when:** exit criterion 5 holds.
