# Phase 3 — Usage, cost and quotas

> **Revised 2026-12-23:** WP-3.7, `QuotaChatClient` is present with no store too, and checks no quota there ([STATUS.md](STATUS.md), section 4). Also: WP-3.3, pending amounts are kept only while an enabled quota gate is registered; the in-memory ledger drops the ids of evicted records and keeps records in time order.

**Goal.** Accounting. One usage record for each call that reached a provider, with its cost from a price table; the usage returned to the caller with each response; a recorder that never holds a call up; the store interfaces with their in-memory implementations; reads, sums and sinks; and quotas for a tenant's tokens and cost.

**Milestone.** M3 — Every call is accounted for.

**Effort.** 10.5 engineer-weeks in 7 work packages.

**Entry criteria.** Phase 1 is complete as far as work packages 1.5, 1.9 and 1.11. Phase 2 is not needed: everything here is built against scripted providers.

**Exit criteria.**

1. Every call that reached a provider has one usage record for each model that was tried, with no prompt and no response in it, and the caller receives `ModelCallUsage` with the response, whole or streamed.
2. A model with no price has a null cost in the record, in the response and in every sum, and is counted as unpriced.
3. With the ledger stalled or failing, calls still complete within `Prism:Gateway:Usage:MaxWait` of their usual time, and every lost record is counted.
4. An ordered shutdown loses no record. A stop without warning loses at most one flush interval.
5. `TCK-GATEWAY-STORE` passes on the in-memory stores.
6. A call that would exceed a tenant's quota is refused before a provider is called, with the quota, the limit, the use and the reset time.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 3.1 | The usage record and metering | L | 1.5, 1.9, 1.11 |
| 3.2 | Prices and cost | M | 3.1 |
| 3.3 | The recorder | L | 3.1 |
| 3.4 | Store interfaces and the in-memory stores | L | 3.3 |
| 3.5 | Reading usage, and sinks | M | 3.4 |
| 3.6 | Quotas and warnings | L | 3.4 |
| 3.7 | With no store | S | 3.5, 3.6 |

---

### WP-3.1 — The usage record and metering

**Requirements:** GW-USE-1, GW-USE-6, GW-API-9; design 04 §2, §3; design 01 §4 · **Depends on:** WP-1.5, WP-1.9, WP-1.11 · **Size:** L

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Usage`), `src/Prism.Gateway` (`Prism.Gateway.Usage`)

| Type | Responsibility |
|---|---|
| `UsageRecord`, `UsageOutcome` | The record of design 04 §2: tenant, kind, connection, provider, model, the five token counts, units, cost, currency, price version, outcome, error code, attempts, duration, time, feature, lane, tags, trace. It has no field that could hold content (GW-USE-6) |
| `UsageMeteringChatClient` | Replaces the placeholder of WP-1.5. Sets the context of the call, checks capabilities (WP-1.7), and when the call ends builds one record for each model that was tried: the one that answered, and each that was left with the outcome `FailedOver`. A failure and a cancellation that reached a provider are recorded too |
| `ModelCallUsage` attachment | Puts the usage on `ChatResponse.AdditionalProperties` under `GatewayKeys.Usage`. In a stream it goes on a last update that the decorator appends after the provider's last (GW-API-9) |
| `UsageMeteringEmbeddingGenerator`, `UsageMeteringReranker` | One record for a request, whatever the number of batches. A reranker records the documents scored as `Units` |
| Token counts | Read from the provider's reported usage only. A response with no usage has no counts and is marked so: it is never counted as zero |

Extraction: starts from Prism-RAG's `UsageMeteringChatClient` and its embedding counterpart.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `UsageMeteringChatClientTests` | Component | one record for a call that succeeded · one for a call that failed after reaching a provider · none for a call refused before any provider · one for each model of a fallback, the left ones marked `FailedOver` · attempts and duration include retries and backoff · tags, feature and lane are the request's · a cancelled stream is recorded with what the provider had reported |
| `UsageRecordShapeTests` | Unit | by reflection, no member of the record is of a type that can hold message content · a serialised record of a call with a marker in its prompt and response does not contain the marker · the committed snapshot of the record's shape |
| `ModelCallUsageTests` | Component | the usage is on a whole response · on the last update of a stream, and on the assembled response · it names the model that answered, the models left and the attempts · a consumer's function-invoking client above the gateway still sees it · embeddings and reranking carry it |

**Coverage:** core thresholds · **Verify:** `test-unit`, `test-component`, `test-parity`

**Done when:** exit criterion 1 holds.

---

### WP-3.2 — Prices and cost

**Requirements:** GW-USE-2, GW-USE-3; design 04 §4 · **Depends on:** WP-3.1 · **Size:** M

**Code** — `src/Prism.Gateway` (`Prism.Gateway.Usage`)

| Type | Responsibility |
|---|---|
| `PriceTable`, `ModelPrice` | Prices per million tokens for uncached input, cached input, cache writes and output, under `Prism:Gateway:Prices:<connection>/<model>`. Read through `IOptionsMonitor`, so a change applies to the next call with no restart |
| `PriceVersion` | A hash of the table in effect. It is on every record and on `ModelCallUsage` (GW-USE-3) |
| `CostCalculator` | Cost from the four counts and the four prices, as a decimal, in `Prism:Gateway:Currency`. No price for the model: the cost is null, and never zero (GW-USE-2) |
| `IModelCatalogue.EstimateCost` | The same arithmetic before a call, for a consumer's budget check |
| The price-change record | When a new table takes effect, the audit action `prices.change` is written through the sink that WP-5.4 completes |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `PriceTableTests` | Unit | a table binds from configuration · a negative price and an unknown model fail validation with the key · a change is seen by the next call · the currency is stated |
| `CostTests` | Unit | each of the four counts at its own price · cached input is not charged twice · rounding is exact in decimal (property test against a reference computation) · a model with no price has a null cost and a null currency · a sum leaves unknown costs out and counts them |
| `PriceVersionTests` | Unit | the version is stable for an unchanged table and across processes · any change of a price changes it · a record keeps the version in effect when its call ended |

**Coverage:** core thresholds; mutation score at least 70% · **Verify:** `test-unit`, `mutation`

**Done when:** exit criterion 2 holds; an operator can change a price in configuration and see it applied to the next call.

---

### WP-3.3 — The recorder

**Requirements:** GW-USE-5, GW-NFR-REL-3; design 04 §5 · **Depends on:** WP-3.1 · **Size:** L

**Code** — `src/Prism.Gateway.Abstractions`, `src/Prism.Gateway` (`Prism.Gateway.Usage`)

| Type | Responsibility |
|---|---|
| `IUsageRecorder` | `RecordAsync` never throws, and returns false when the record was dropped. `FlushAsync` writes everything that waits |
| `ChannelUsageRecorder` | A bounded channel of `Capacity` (10,000). When it is full a call waits at most `MaxWait` (50 ms), and then the record is dropped and counted in `prism.gateway.usage.dropped` |
| `UsageFlushService` | A hosted service: takes up to `BatchSize` (100) records, or flushes when the oldest is `FlushInterval` (2 s) old; groups by tenant; appends up to `FlushConcurrency` (4) tenants at a time; retries a failed append with backoff and then drops and counts |
| Shutdown | On an ordered stop, the service drains the channel within `ShutdownTimeout` (10 s). Records still unwritten after it are counted with the reason `shutdown` |
| `PendingUsage` | What this process has recorded and not yet flushed, for each tenant, which the quota check adds to the store's counters (WP-3.6). Kept only while an enabled quota gate is registered; otherwise a record is dropped from it at commit, so that with quotas off it does not grow without bound |

Extraction: starts from Prism-RAG's usage channel, with the same capacity, batch size and interval.

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `UsageRecorderTests` | Component | a record is flushed by size and by age · a full channel delays a call by at most the maximum wait, then drops and counts · a ledger that throws fails no call · a failed append is retried and then dropped with its reason · one tenant's slow append does not hold another's · the recorder never throws into a call |
| `UsageLossTests` | Component | an ordered shutdown flushes everything that waits · a shutdown past its timeout counts what it lost · a stop without warning loses only records younger than the flush interval, shown with a fake clock and a process-kill simulation |
| `UsageRecordingBenchmark` | Perf | what `RecordAsync` adds to a call with the in-memory ledger (the PostgreSQL measure is WP-4.3) |

**Coverage:** core thresholds · **Verify:** `test-component`, `bench`

**Done when:** exit criteria 3 and 4 hold.

---

### WP-3.4 — Store interfaces and the in-memory stores

**Requirements:** GW-STO-1, GW-USE-4, GW-DX-1; design 05 §3, §7 · **Depends on:** WP-3.3 · **Size:** L

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Storage`), `src/Prism.Gateway` (`Prism.Gateway.Storage.InMemory`), `src/Prism.Gateway.Conformance`

| Type | Responsibility |
|---|---|
| `IUsageLedger` | `AppendAsync` (which also adds to the tenant's quota counters, atomically, and skips a record it already holds), `QueryAsync`, `SumAsync`, `RemoveTagsAsync`, `PurgeAsync`, `DeleteTenantAsync`, `ExportTenantAsync`; `AppendResult`, `UsageRemoval` |
| `IQuotaStore` | `GetLimitsAsync`, `SetLimitsAsync`, `GetUsageAsync`, `MarkWarnedAsync`; `QuotaSnapshot`, `QuotaCounter` |
| `ITenantSettingsStore`, `ITenantSettingsChanges` | Versioned settings with an expected-version update; `TenantSettingsVersion` |
| `IGatewayManagementReader`, `GatewayManagementScope` | The one path that reads more than one tenant |
| `InMemoryUsageLedger`, `InMemoryQuotaStore`, `InMemoryTenantSettingsStore` | Thread-safe, keyed by tenant first, bounded by `Prism:Gateway:Stores:InMemory:MaxRecordsPerTenant`. The ledger evicts the oldest records with their ids, so a long-running process holds a bounded set, and keeps its records in time order as they arrive, so that an append past the bound does not re-sort them. Registered by `AddPrismGateway`, so that the gateway works with no external service but a model provider (GW-DX-1) |
| `StoreConformance` (`TCK-GATEWAY-STORE`) | The abstract test classes of design 10 §7.4, one for each interface |

**Tests** — `src/Prism.Gateway.Conformance`, `tests/Prism.Gateway.Conformance.Tests`, `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `TCK-GATEWAY-STORE` on the in-memory stores | Conformance | every case of design 10 §7.4 |
| `ConformanceKitSelfTests` | Conformance | the suite fails a ledger that counts a duplicate twice · one that updates counters outside the append · a settings store that accepts a stale version · a store that ignores the tenant (adds to WP-2.1) |
| `SingleLedgerTests` | Component | calls made by two products in one process, with different features, are in one ledger and are told apart by feature · a sum over the tenant counts both |
| `EmbeddedGatewayTests` | Component | `AddPrismGateway` with a provider and nothing else serves calls, records usage in memory and answers usage reads · no socket is opened but to the provider |

**Coverage:** core thresholds · **Verify:** `test-conformance`, `test-component`

**Done when:** exit criterion 5 holds; a store adapter author can run the suite with one factory.

---

### WP-3.5 — Reading usage, and sinks

**Requirements:** GW-USE-7, GW-USE-8, GW-NFR-REL-1; design 04 §7, §8 · **Depends on:** WP-3.4 · **Size:** M

**Code** — `src/Prism.Gateway.Abstractions` (`Prism.Gateway.Management`, `Prism.Gateway.Hosting`), `src/Prism.Gateway`

| Type | Responsibility |
|---|---|
| `IUsageReader` | `QueryAsync`, `SumAsync` and `SumAllTenantsAsync`, each taking the caller. The permission checks are a seam that WP-5.3 fills |
| `UsageFilter`, `UsageQuery`, `UsagePage`, `UsageSumQuery`, `UsageDimension`, `UsageSum` | Reads by tenant, period, kind, connection, model, feature, outcome and tag, as keyset pages and as sums grouped by any of the dimensions (GW-USE-7) |
| `IUsageSink`, `AddUsageSink<T>` | A host receives every record in batches |
| `UsageSinkDispatcher` | Each sink has its own bounded queue and task. A sink that throws or stalls loses its own batches, which are counted, and affects neither a call nor the ledger nor another sink (GW-USE-8, GW-NFR-REL-1) |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `UsageReaderTests` | Component | each filter and each tag · pages are stable while records arrive · sums by each dimension and by several · unknown costs are left out of a sum and counted in `UnpricedCalls` · a page size above the maximum is refused |
| `UsageSinkTests` | Component | every record reaches every sink once · a sink that throws is counted and the others receive the batch · a sink that stalls fills its own queue only · sinks are flushed on an ordered shutdown |
| `OptionalComponentFailureTests` | Component | with a failing sink, a failing telemetry listener and a failing warning handler, every call completes with its response and its usage |

**Coverage:** core thresholds · **Verify:** `test-component`

**Done when:** an operator can answer "what did this tenant spend on this model this month" from the gateway, and a host can copy every record elsewhere without risk to a call.

---

### WP-3.6 — Quotas and warnings

**Requirements:** GW-QTA-1, GW-QTA-2, GW-QTA-3, GW-QTA-4; design 04 §9, §10 · **Depends on:** WP-3.4 · **Size:** L

**Code** — `src/Prism.Gateway.Abstractions`, `src/Prism.Gateway` (`Prism.Gateway.Quotas`)

| Type | Responsibility |
|---|---|
| `TenantQuotas`, `QuotaKind` | Tokens and cost, in a day and in a month, in UTC. The effective limit is the lower of the operator's assignment, the tenant's own cap and `Prism:Gateway:Quotas:Defaults` |
| `QuotaChatClient`, `QuotaEmbeddingGenerator`, `QuotaReranker` | Replace the placeholders. Before a call: read the tenant's counters through `QuotaCounterCache`, add `PendingUsage`, and refuse when a limit is reached. A call that is admitted is finished and counted, even if it crosses the limit (GW-QTA-2) |
| `QuotaCounterCache` | The tenant's `QuotaSnapshot`, no older than `MaxStaleness` (5 s), read with `ReadTimeout` (2 s). A read that fails or times out refuses the call with `gateway.unavailable` |
| `QuotaExceededException` | Code `quota.exceeded`; names the quota, the limit, the use and `ResetsAt`, with `RetryAfter` as the time until then |
| `QuotaWarnings` | When a tenant passes `WarningShare` (0.8) of a quota: one log record and one count in `prism.gateway.quota.warnings` for a tenant, a quota and a period, made once across instances by `MarkWarnedAsync` |
| Scope | The counters are the tenant's, whatever product made the call (GW-QTA-4) |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `QuotaChatClientTests` | Component | a call under every limit passes · each of the four quotas refuses at its limit, before any provider call · the refusal carries the quota, the limit, the use and the reset time · an admitted call that crosses the limit completes and is counted · unflushed usage of this process counts · counters older than the staleness bound are read again · a new day and a new month start at zero in UTC · another tenant is unaffected · a counter read that fails refuses the call |
| `QuotaWarningTests` | Component | one warning when the share is passed · none again in the same period · one again in the next · two instances raise one between them · a configured share is honoured |
| `QuotaAcrossProductsTests` | Component | calls with different features, as two products would make them, count against one quota · embeddings and reranking count with chat |

**Coverage:** core thresholds; mutation score at least 70% · **Verify:** `test-component`, `mutation`

**Done when:** exit criterion 6 holds.

---

### WP-3.7 — With no store

**Requirements:** GW-STO-5; design 04 §12 · **Depends on:** WP-3.5, WP-3.6 · **Size:** S

**Code** — `src/Prism.Gateway`

| Type | Responsibility |
|---|---|
| `WithoutStores()` | The builder method of design 04 §12. Removes the three stores. The flush hands batches straight to the sinks. The quota decorators are not built. Tenant settings come from configuration and the host's source only. Management operations that need a store throw `GatewayConfigurationException` with the fix |
| Start-up log | States that no ledger is kept and that quotas are off |

**Tests** — `tests/Prism.Gateway.Tests`

| Test class | Tier | Cases |
|---|---|---|
| `NoStoreModeTests` | Component | calls work · the caller receives its usage · every record reaches the sinks · the quota decorator is present (design 02 §1) and checks no quota · a usage read fails with a clear error · configuring a quota with no store fails start-up with the fix |

**Coverage:** core thresholds · **Verify:** `test-component`

**Done when:** a host that wants no ledger runs the gateway with nothing but a provider, and loses no usage that it chose to receive through a sink.
