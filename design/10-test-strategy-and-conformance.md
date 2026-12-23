# 10 — Test Strategy and Conformance

> **Revised 2026-12-23:** the scripted endpoint and the architecture rules are built without WireMock.Net and NetArchTest ([implementation/STATUS.md](../implementation/STATUS.md), section 4).

This document specifies how Prism Gateway is tested: the tiers, the tooling, the testing package that consumers also use, what each area must prove and in which test class, the probe that pins the behaviour of `Microsoft.Extensions.AI`, the conformance suites case by case, performance tests and the reference deployment, security tests, the gates of the pipeline, and the release criteria. It satisfies GW-TST-1 to GW-TST-3, GW-EXT-4, GW-TEN-5, GW-PLT-5, GW-PLT-11, GW-NFR-MNT-1, GW-NFR-SEC-1, GW-NFR-SEC-2, section 8.1 and section 10 of the [requirements](../requirements/system-requirements.md).

Nothing is built, and no test named here has been run. Test class names are normative: the [traceability matrix](11-requirements-traceability.md) cites them, and the release check looks for them in the compiled test assemblies. Numbers are proposals.

## 1. Principles

| Principle | Consequence |
|---|---|
| Every requirement has a verification | A test class, a gate, a pipeline matrix or a recorded review, named in [11](11-requirements-traceability.md). A requirement with none fails the release check |
| No network in the tiers of a pull request | Providers are scripted. A real provider is reached only in the Live tier, which is never a gate |
| No waiting | Every delay, timeout, backoff, expiry and period comes from `TimeProvider`, and a test advances a fake clock |
| A contract is tested once, for every implementation | A provider or a store is proved by a published suite, whoever wrote it (GW-EXT-4) |
| Parity before change | An extracted part passes the tests it passed in Prism-RAG before it is widened ([08](08-extraction-and-adoption.md), section 6) |
| A check is tested failing | Each check that guards a tenant, a policy or a quota has a test in which it throws and one in which it times out, and in both the call is refused (GW-SEC-9) |
| Secrets and content are hunted | Tests place a known marker in a credential and in a prompt, and search every sink for it |

## 2. Test tiers

Every test carries the trait `Category`.

| Tier | Needs | Runs | Holds |
|---|---|---|---|
| Unit | Nothing | Every pull request | Decorators, policies, records, the catalogue, the price table, the limiter, options and their validators |
| Component | Nothing: `GatewayTestHost`, in-memory stores, scripted providers, a fake clock | Every pull request | A request from `IModelGateway` to a scripted provider and back; management operations; the recorder |
| Conformance | Nothing in memory; containers otherwise | In memory on every pull request; on the matrix nightly | The five suites of section 7 |
| Integration | A container engine: PostgreSQL, a scripted HTTP endpoint, an Ollama server with the reference models | Changed projects on a pull request; all nightly | The PostgreSQL stores, migrations, the provider packages over HTTP, the server package, the tool |
| Security | A container engine | Nightly; on a pull request that touches tenancy, secrets or the transport | Isolation, capture of secrets and content, the endpoint guard, transport |
| Perf | The reference deployment of section 8 | Weekly; before a release | Benchmarks and load tests |
| Samples | Nothing | Every pull request | The quick start and each sample, with the scripted model |
| Release | Everything | Before a release | The release check of section 11 |
| Live | Real credentials | By hand | The provider packages against the vendors. Never a gate |

## 3. Tooling

| Purpose | Tool |
|---|---|
| Test framework and runner | xunit.v3 on `Microsoft.Testing.Platform` |
| Assertions, substitutes, snapshots | AwesomeAssertions, NSubstitute, Verify |
| Property tests | CsCheck: token buckets, batching plans, quota arithmetic, the narrowing rule |
| Containers | Testcontainers: PostgreSQL 15 to 18, Ollama |
| A scripted HTTP endpoint | `ConformanceEndpoint`, an `HttpMessageHandler` given to the provider as its transport: each provider's error table, streams that break, retry-after headers. It needs no socket and proves that the transport is used |
| Architecture rules | Reflection over the built assemblies, and inspection of the sources |
| Benchmarks | BenchmarkDotNet; a load driver built on the scripted provider |
| Coverage and mutation | The coverage extension of `Microsoft.Testing.Platform`, ReportGenerator, Stryker |

The pinned versions are in the [architecture document](../architecture/prism-gateway-architecture.md), section 9.

## 4. The testing package

`PrismAI.Gateway.Testing` is a product: consumers test with it, and Prism-Agents' testing package builds on it. It lets a consumer be tested without network access (GW-TST-1).

| Type | Purpose | Requirement |
|---|---|---|
| `ScriptedChatClient` | An `IChatClient` that answers from a script: text, tool calls, usage, finish reasons, delays and failures, as a whole response or as a stream in chunks. It records the requests it received. A script that runs out fails the test with the unexpected request | GW-TST-1 |
| `ScriptedModelProvider` | An `IModelProvider` for chat, embeddings and reranking over scripted clients, with a catalogue that the test declares. A whole gateway can run on it | GW-TST-1 |
| `HashEmbeddingGenerator` | A deterministic embedding generator: the vector is derived from a hash of the text, with the dimensions asked for, so equal texts have equal vectors and a test needs no model | GW-TST-1 |
| `RecordedEmbeddingGenerator` | Replays recorded vectors by text | GW-TST-2 |
| `RecordingChatClient`, `ReplayChatClient`, `Cassette` | Record the model exchanges of a run against a real provider, and replay them in a test. A cassette is a readable file. A request that differs from the recording is a miss with a readable difference, never a silent pass. A cassette passes the redactor before it is written, and a known secret pattern stops the recording | GW-TST-2 |
| `ScriptedReranker` | Scores documents from a script | GW-TST-3 |
| `UnreachableModelProvider` | A provider whose every call fails as a named error: refused, timed out, unavailable, throttled with a retry time | GW-TST-3 |
| `RecordingUsageSink` | An `IUsageSink` that keeps what it received, and can be told to fail or to stall | GW-TST-3 |
| The clock | `FakeTimeProvider` of .NET, wired through `GatewayTestHost` | GW-TST-3 |
| `GatewayTestHost` | A gateway with in-memory stores, a scripted provider, a fake clock and an authoriser that grants what the test says, in one call. `WithTenant`, `WithModel`, `WithPrices`, `WithQuota`, `WithPostgreSql` | — |

## 5. What each area must prove

| Area | Test classes | What they prove |
|---|---|---|
| Platform | `FrameworkAbstractionRuleTests`, `PackageDependencyRuleTests`, `PreviewDependencyRuleTests`, `AsyncSignatureRuleTests`, `SuiteContractNamesTests`, `HostIntegrationTests`, `OptionsValidationTests`, `SharedRegistrationTests` | The rules of [01](01-solution-structure-and-contracts.md), section 3. A second `AddPrismGateway` adds nothing. Every invalid option is reported with its key and its fix |
| Asking for a model | `ModelGatewayResolutionTests`, `ModelRequestTests`, `ClientCacheTests`, `ModelParameterTests`, `ConsumerDecoratorTests`, `ModelCallUsageTests` | Each step of resolution and each refusal. The cache key holds the tenant. A caller's parameter wins. The usage is on the response and on the last update |
| The pipeline | `ChatPipelineOrderTests`, `StreamingForwardTests`, `RetryChatClientTests`, `TimeoutTests`, `DeadlineTests`, `FallbackChatClientTests`, `EmbeddingNoFallbackTests`, `RateLimitingChatClientTests`, `RetryLevelTests`, `TruncatedStreamTests`, `BatchingEmbeddingGeneratorTests`, `RerankPipelineTests`, `PromptCacheUsageTests` | The order of the decorators. No update is held back. Every row of the retry and fallback tables of [02](02-call-pipeline.md). Nothing goes beyond the deadline. A stream is never retried or failed over after its first update |
| Providers and the catalogue | `ConnectionDefinitionTests`, `ConnectionPrecedenceTests`, `ConnectionSourceTests`, `ErrorMappingTests`, `SdkRetryDisabledTests`, `ConnectionCheckTests`, `ModelDescriptorTests`, `CatalogueSourcesTests`, `CatalogueTests`, `CapabilityCheckTests`, `RouteResolutionTests`, `DefaultModelTests`, `TokenCounterTests`, `ThirdPartyProviderSampleTests` | The order of sources. Each row of each provider's error table. An unknown model is refused. Each capability is checked before a provider is called |
| Usage and cost | `UsageMeteringChatClientTests`, `UsageRecordShapeTests`, `PriceTableTests`, `CostTests`, `PriceVersionTests`, `UsageRecorderTests`, `UsageLossTests`, `UsageReaderTests`, `UsageSinkTests`, `UsageRetentionTests`, `SingleLedgerTests` | One record for each model that was tried. No price is a null cost. A full channel drops and counts. An ordered shutdown loses nothing. A record holds no content |
| Quotas | `QuotaChatClientTests`, `QuotaWarningTests`, `QuotaAcrossProductsTests` | Refusal with the quota, the limit and the reset time. An admitted call is finished and counted. One warning in a period. Calls of two products count against one quota |
| Tenancy | `TenantRequiredTests`, `TenantSettingsTests`, `SettingsNarrowingTests`, `TenantSettingsReloadTests`, `TenantClientIsolationTests`, `TenantArgumentRuleTests`, `CrossTenantOperationTests`, `TenantDeletionTests`, `TenantExportTests` | An empty tenant is refused. No setting widens what the deployment allows. Two tenants never share a client, a bucket or a counter |
| Security | `SecretCaptureTests`, `SecretRotationTests`, `EndpointGuardTests`, `TransportSecurityTests`, `ContentCaptureTests`, `RedactionTests`, `AuthorizationMatrixTests`, `AuditCoverageTests`, `FailClosedTests`, `EgressInventoryTests` | Section 9 |
| Storage | `MigrationTests`, `SchemaGuardTests`, `DatabaseRoleTests`, `RowLevelSecurityTests`, `RollingUpgradeTests`, `NoStoreModeTests`, `PostgreSqlOnlyDeploymentTests` | The schema from nothing. A host refuses an unsupported schema. The application role cannot change the schema. With no store, usage reaches the caller and the sinks |
| Observability | `TelemetryShapeTests`, `MetricNamesTests`, `LogScopeTests`, `HealthCheckTests`, `OptionalComponentFailureTests`, `TimeoutCoverageTests` | The span tree and the instrument list match their snapshots. A failing exporter or sink fails no call. Every network call has a timeout |
| Serving and tooling | `ServerChatRouteTests`, `ServerEmbeddingRouteTests`, `OpenAiClientCompatibilityTests`, `ServerTenantResolutionTests`, `ServerManagementRouteTests`, `ReferenceHostImageTests`, `CliTests`, `EmbeddedGatewayTests`, `QuickStartSampleTests` | A client written for OpenAI's API works. The tenant comes from the credential. Each management route needs its permission |
| The testing package | `ScriptedChatClientTests`, `HashEmbeddingGeneratorTests`, `CassetteTests`, `TestDoublesTests` | A script is returned in order, whole and streamed. Equal texts give equal vectors. A recorded run replays, and a changed request is a miss. Each double fails as it is told to |
| Extensibility | `ExtensionPointReplacementTests`, `ErrorCatalogueTests`, `ConformanceKitSelfTests`, `ExtractionParityTests` | Each extension point can be replaced. No error code is removed. Each suite fails a deliberately broken implementation |
| Scale | `TwoInstanceTests`, `ConcurrentCallsTests`, `TenantFairnessLoadTests` | Two instances share quotas through the store. Section 8 |

## 6. The probe

A probe project compiles and runs against the pinned version of `Microsoft.Extensions.AI`, and fails the build when a type or a behaviour that the gateway relies on has changed (GW-PLT-11, a Should). It is the test class `ExtensionsAiProbeTests` in the project `Prism.Gateway.Probe`, which references `Microsoft.Extensions.AI` and nothing of the gateway, so that a failure can only mean that the framework changed.

| # | Behaviour that is pinned | Relied on by |
|---|---|---|
| P1 | `OpenTelemetryChatClient` and `OpenTelemetryEmbeddingGenerator` take a source name, and a switch for content that is set in code | [02](02-call-pipeline.md), sections 1 and 9 |
| P2 | The telemetry decorator reads the provider and the model from the `ChatClientMetadata` of the client beneath it, and its span is the current activity while that client runs | Decorator 7 |
| P3 | Assembling updates into a `ChatResponse` merges their `AdditionalProperties`, and an update with no role and no content adds no message | The usage on the last update |
| P4 | A streamed response reports its usage as `UsageContent` | Metering; the rate limiter's reconciliation |
| P5 | `ChatOptions.Clone` copies every member, `Reasoning` and `AdditionalProperties` included | Parameters |
| P6 | A value put in an `AsyncLocal` before a call of `MoveNextAsync` is visible to the iterators beneath it for that step | The context of a call |
| P7 | A `FunctionInvokingChatClient` above a client passes the `AdditionalProperties` of the final response to its caller, and reports the usage of every inner call | Prism-Agents, which reads `ModelCallUsage` above the function-invoking client |
| P8 | `GeneratedEmbeddings<Embedding<float>>` carries `Usage`, and keeps the order of its inputs | The embedding pipeline |
| P9 | Each provider's SDK accepts a transport and a retry count of zero through its client options | Each provider package; one probe case for each SDK, in the package's own test project |

P1 to P6 are the behaviours that [02](02-call-pipeline.md), section 14 lists. P7 to P9 are added here. The probe runs on every pull request, and in the version matrix of section 10 at the lowest and the highest supported version of `Microsoft.Extensions.AI` (GW-PLT-5). A recorded summary of its output for each supported version is committed, and a difference fails the build and prints what changed.

## 7. The conformance suites

Each extension point for providers and store adapters has a conformance suite, published in the package `PrismAI.Gateway.Conformance`, that every implementation must pass, whoever wrote it (GW-EXT-4). A suite is a set of abstract test classes. An implementer derives one class and supplies a factory.

```csharp
public sealed class MyProviderChatConformance : ChatModelConformance
{
    protected override IChatModelProvider CreateProvider() => new MyProvider();
    protected override ConformanceEndpoint Endpoint => ConformanceEndpoint.Scripted;   // or Live, with a model name
}
```

A suite for providers runs against a scripted HTTP endpoint that the package starts, so that every failure can be produced on demand. The same cases can be pointed at a live model in the Live tier.

### 7.1 `TCK-MODEL-CHAT`

It starts from Prism-RAG's kit of the same name. The cases that kit has are kept unchanged; cases marked *new* are added.

| Group | Cases |
|---|---|
| A whole response | Text · a finish reason · usage with input and output counts · the model named in the response and in the metadata |
| A stream | Updates arrive in order · the text of the updates equals the whole response · usage arrives as `UsageContent` · a finish reason on the last update |
| Tools | A tool declaration reaches the provider · a tool call is returned with its name, its identifier and JSON arguments · a tool result is accepted · parallel tool calls where the model declares them · tool calls in a stream |
| Structured output | A JSON schema is sent · the response parses against it · a model that does not declare it is not given one |
| Inputs | An image part where the model declares image input · system instructions · a long history |
| Parameters | Temperature, the output limit, stop sequences and a seed reach the provider · a provider-only option passes through `AdditionalProperties` |
| Errors | One case for each row of the error table of [03](03-providers-and-catalogue.md), section 10: the exception type, the code, `Retryable`, and `RetryAfter` from the header · no exception of the SDK escapes · the message holds no credential and no prompt |
| A broken stream | A stream that ends before its first update is `ModelUnavailableException` · one that ends after it with no finish reason is `ModelResponseException` |
| Retries are off | *new* · One failed request to the endpoint is one request: the SDK did not retry |
| The transport | *new* · Every request went through the transport that was given |
| Cancellation | A cancelled token ends the request and the `OperationCanceledException` passes through |
| Concurrency | One client serves 64 concurrent calls with no cross-talk |
| Usage in one form | *new* · Cache counts are parts of the input count, and reasoning is a part of the output count |
| Reasoning | Reasoning content is delivered as reasoning, and is not part of the answer text, where the model declares it |

### 7.2 `TCK-MODEL-EMBED`

| Group | Cases |
|---|---|
| Vectors | One vector for each input, in order · the declared dimensions · equal inputs give equal vectors · usage is reported |
| Batches | 1, 128 and 1,000 inputs · an empty input list returns an empty result with no request |
| Dimensions | A request for a size the model can shorten to · a request for another size is refused |
| Errors, retries off, transport, cancellation | As in the chat suite |

### 7.3 `TCK-MODEL-RERANK`

| Group | Cases |
|---|---|
| Results | Best first · each index is a position in the request · at most `topN` results · scores do not rise down the list · usage or the count of documents is reported |
| Errors, retries off, transport, cancellation | As in the chat suite |

### 7.4 `TCK-GATEWAY-STORE`

For an implementation of `IUsageLedger`, `IQuotaStore` and `ITenantSettingsStore`. It runs on the in-memory stores and on PostgreSQL 15 to 18.

| Interface | Cases |
|---|---|
| `IUsageLedger` | An appended batch is read back with every field · a record that is appended twice is counted once, and the result says so · an append adds to the four quota counters in the same transaction · a failed append changes neither records nor counters · queries by each filter and each tag · keyset pages are stable while records arrive · sums by each dimension · a sum of costs leaves unknown costs out and counts them · `RemoveTagsAsync` clears the three tags and leaves counts and sums unchanged · `PurgeAsync` removes what is older and nothing else · `DeleteTenantAsync` and `ExportTenantAsync` |
| `IQuotaStore` | Limits are set and read · no assignment is null · counters are per kind and period in UTC · a new day and a new month start at zero · `MarkWarnedAsync` succeeds once for a tenant, a kind and a period, under concurrency |
| `ITenantSettingsStore` | Versions start at 1 and rise by 1 · an update with a stale expected version is refused · an old version can be read · every version is listed newest first · a change is announced through `ITenantSettingsChanges` |
| Every interface | Every operation needs a tenant · an operation with another tenant's identifier finds nothing · cancellation is honoured |

### 7.5 `TCK-GATEWAY-TENANCY`

A tenant isolation test suite attempts reads and writes across tenants, including with guessed identifiers, and runs against every store adapter as part of its conformance suite (GW-TEN-5).

| Group | Cases |
|---|---|
| Through the interfaces | Two tenants hold data of the same shape. With tenant A's argument and tenant B's identifiers: every read finds nothing, every write changes nothing, and the answer does not differ from that for an identifier that does not exist |
| Through SQL, for a database adapter | Under the application role, with tenant A's session setting: a `SELECT` without a `WHERE` clause returns only A's rows on every table · an `INSERT`, `UPDATE` and `DELETE` for B's rows fails or changes nothing · with no session setting, nothing is returned and nothing is written |
| The schema | Every table but `schema_info` has `tenant_id` first in its key, row-level security enabled and forced, and four policies. A table added without them fails the suite |
| Roles | The application role cannot create, alter or drop, cannot disable row-level security, and has no `BYPASSRLS` |
| Across tenants | Only `IGatewayManagementReader`, with its scope, reads more than one tenant |

`ConformanceKitSelfTests` runs each suite against deliberately broken implementations and expects it to fail: a provider that lets an SDK exception escape, one that retries, a ledger that counts a duplicate twice, a store that ignores the tenant.

**Ollama's reference models (GW-PRV-10).** The suites run for Ollama against `llama3.2:3b` for chat and `nomic-embed-text` for embeddings, pinned by digest in the test project. The names are proposals, to be confirmed when the work starts.

## 8. Performance tests and the reference deployment

**The reference deployment.** It is defined as code in the repository, so that a budget always refers to the same thing.

| Part | Definition |
|---|---|
| The host | One process on 4 virtual processors and 8 GB of memory, on Linux x64, with the gateway embedded and the server package mapped |
| The store | PostgreSQL 17 on 4 virtual processors and 16 GB, on a separate machine in the same network, with default settings and the gateway's schema |
| The provider | The scripted HTTP endpoint on a third machine, which answers after a fixed 200 ms and streams 50 updates at 20 ms intervals, so that what is measured is the gateway |
| The load | 100 tenants, three models, a mix of 80% chat and 20% embeddings, 20% of chat calls streamed |

| Test | Measures | Budget | Requirement |
|---|---|---|---|
| `CallOverheadBenchmark` | The time of a chat call outside the provider, in process, with the in-memory store | At most 2 ms at the 95th percentile | GW-NFR-PERF-1 |
| `StreamingLatencyBenchmark` | The time from an update's arrival to its delivery | At most 1 ms at the 95th percentile | GW-NFR-PERF-2 |
| `ConcurrentCallsTests` | 1,000 calls waiting on the provider in one process: thread count, memory, and that all complete | No blocked thread per call; the thread pool does not grow with the calls | GW-NFR-PERF-3 |
| `UsageRecordingBenchmark` | What recording usage adds to a call, on the reference deployment with PostgreSQL | At most 1 ms at the 95th percentile | GW-NFR-PERF-4 |
| `TenantFairnessLoadTests` | The overhead of a quiet tenant's calls while another tenant runs at its rate limit and its quota | At most 10% more at the 95th percentile | GW-NFR-SCL-2 |
| `StoreTimeBudgetTests` | The round trips and the time of an append, a counter read and a settings read | The budgets of [05](05-data-design.md), section 9 | — |
| `RequestCostBenchmark` | The time and the allocations of `GetChatClientAsync` with warm caches | Within the budget of [02](02-call-pipeline.md), section 13 | GW-API-4 |

A result outside its budget fails the weekly run and blocks a release. Each report records the commit, the machine and the versions, and is compared with the one before, so that a regression is seen before it breaks a budget.

## 9. Security tests

| Test class | Proves | Requirement |
|---|---|---|
| `SecretCaptureTests` | A known credential, used in a call, a check and a failure, appears in no log record, span, metric, usage record, audit record, exception message, cassette or health report | GW-SEC-1 |
| `SecretRotationTests` | A rotated credential is used within the maximum age, with no restart. A refused credential removes the cached client | GW-SEC-2 |
| `EndpointGuardTests` | A tenant's endpoint is refused when no guard is registered, and when the guard says no. The address that is connected to is the address that was checked | GW-SEC-3 |
| `TransportSecurityTests` | Plain HTTP needs the setting on the connection. An invalid certificate is refused. No option switches validation off | GW-SEC-4 |
| `ContentCaptureTests` | A marker in a prompt and in a response appears in no span, metric or log unless the operator and the tenant both turned capture on, and then only after redaction | GW-SEC-5 |
| `RedactionTests` | The redactor runs on outbound text and on captured content. A redactor that throws refuses the call | GW-SEC-6 |
| `AuthorizationMatrixTests` | For each management operation and each permission: allowed with it, refused without it. The matrix is a committed table, and an operation with no row fails the test | GW-SEC-7 |
| `AuditCoverageTests` | Each action of [06](06-tenancy-and-security.md), section 10 writes one record with its fields. A refusal is audited | GW-SEC-8 |
| `FailClosedTests` | For the tenant's settings, the policy, the quota read and the authoriser: when each throws and when each times out, the call or the operation is refused | GW-SEC-9 |
| `EgressInventoryTests` | In a run that exercises every feature, the only hosts that were connected to are the configured providers and the store | GW-SEC-10 |
| `TCK-GATEWAY-TENANCY` | Section 7.5 | GW-TEN-4, GW-TEN-5 |

A security review of credentials, tenancy and the guard on tenants' endpoints is held before a release, by a reviewer who did not build them. Its record is a release criterion. The project publishes a security policy with a private channel for reporting vulnerabilities (GW-NFR-SEC-2, verified by review).

## 10. Gates and the pipeline

| Gate | Rule | Requirement |
|---|---|---|
| Coverage | At least 80% of the lines of the core packages `PrismAI.Gateway.Abstractions` and `PrismAI.Gateway`, counted over the unit, component and in-memory conformance tiers. At least 70% for provider and store packages. At least 90% of the changed lines of a pull request | GW-NFR-MNT-1 |
| Mutation | A score of at least 70% for retry, fallback, the rate limiter, quota arithmetic, cost and the narrowing rule, nightly | — |
| Architecture | The rules of [01](01-solution-structure-and-contracts.md), section 3 | GW-PLT-2 to GW-PLT-4, GW-PLT-7 |
| Public API | A change with no entry in the unshipped baseline fails. A breaking change needs a major version | GW-EXT-2 |
| Documentation comments | A public member without one is a build error | GW-NFR-MNT-2 |
| Licences | Every package of the resolved graph is on the allow-list. The notices are regenerated | GW-NFR-LIC-2, GW-NFR-LIC-3 |
| Vulnerabilities | A known high or critical vulnerability in a dependency fails the build | GW-NFR-SEC-1 |
| The probe | Section 6 | GW-PLT-11 |
| The documentation build | Compiled samples compile, links resolve, generated references are current | GW-DX-2 |

| Stage | Trigger | Runs |
|---|---|---|
| Pull request | A change under `Prism-Gateway/` | Format, build with warnings as errors, the gates above, the Unit, Component, in-memory Conformance and Samples tiers, Integration for the projects that changed |
| Nightly | Schedule | Everything in full; the conformance suites on PostgreSQL 15 to 18 and on the three provider packages; the Security tier; mutation; the version matrix |
| Weekly | Schedule | The Perf tier on the reference deployment; the platform matrix |
| Release | A tag | Everything above; packing, signing, the bill of materials, the vulnerability scan; the release check |

**The matrices.**

| Matrix | Cells | Requirement |
|---|---|---|
| `Microsoft.Extensions.AI` | The lowest and the highest version of the supported range: the probe, the Unit and Component tiers, the conformance suites in memory | GW-PLT-5 |
| .NET | Every version that Microsoft supports when the release ships | GW-NFR-MNT-3 |
| Platform | Windows, Linux x64, Linux arm64 and macOS; and a Linux container | GW-NFR-PRT-1 |
| PostgreSQL | 15, 16, 17 and 18 | GW-STO-1 |

**Release artefacts (GW-NFR-SEC-1, a Should).** Packages are signed, reproducible from the tag, and ship with a bill of materials. The release pipeline verifies the signatures before it publishes.

## 11. The release criteria

Version 1.0 is ready when every criterion of section 10 of the requirements holds. `release-check` is a script of the build that checks each one and writes a report that is attached to the release.

| # | Criterion | Checked by |
|---|---|---|
| 1 | Every Must requirement has a passing verification. Each Should that slipped is recorded with its reason | For every row of [11](11-requirements-traceability.md): each named test class exists in the compiled assemblies and passed; each gate and matrix has its recorded result; each review has a signed record. A Should with no passing verification needs an entry in the list of slipped requirements |
| 2 | The supported providers pass their conformance suites, for chat and for embeddings, on every supported .NET version, on Windows, Linux and macOS | The nightly matrix on the release candidate: `TCK-MODEL-CHAT` for the three packages, `TCK-MODEL-EMBED` for OpenAI and Ollama, against the scripted endpoint; and one recorded Live run for each provider |
| 3 | The PostgreSQL stores pass their conformance suite and the tenant isolation suite | `TCK-GATEWAY-STORE` and `TCK-GATEWAY-TENANCY` on PostgreSQL 15 to 18 |
| 4 | Prism-Agents builds and passes its own suites on the gateway | A pipeline job that builds Prism-Agents against the candidate packages and runs its unit, component and conformance tiers. Until Prism-Agents has code, this criterion is met by its testing package and its model-access tests alone, and the release note says so |
| 5 | Each extracted part has passed the kit it passed in Prism-RAG | `ExtractionParityTests` on the frozen kits, and the reviewed extraction record ([08](08-extraction-and-adoption.md), section 6) |
| 6 | A security review of credentials, tenancy and the guard on tenants' endpoints has no open finding of high severity | The signed review record of section 9 |
| 7 | The documentation of GW-DX-2 is complete | The documentation build, and a recorded review by a reader who was not on the project |

## 12. Definition of done

A change is done when:

1. Its tests were written first, in the tier this document names, and pass.
2. The gates of section 10 pass for the projects it touched.
3. A new member of an extension point has a case in its conformance suite and an in-memory implementation.
4. A new table with a tenant has its four policies in the same migration and is covered by `TCK-GATEWAY-TENANCY`.
5. A new option is validated at start-up, with an error that names the key and the fix, and is in the configuration reference.
6. A new check has its two fail-closed tests.
7. A new error code, metric, span attribute, log event, permission or audit action is in its committed list, and the list's test passes.
8. The traceability matrix names the test that proves any requirement the change delivers.
