# 04 — Usage, Cost and Quotas

> **Revised 2026-12-23:** section 7, sums use the roll-up only inside the span `rollup_state` says it covers, and fall back to the records after a late record; section 9, pending amounts are kept only while a quota gate is enabled; section 11, how `usage purge` drops partitions ([implementation/STATUS.md](../implementation/STATUS.md), section 4).

This document specifies how Prism Gateway accounts for model calls: the usage record, how a call is metered, how cost is derived from the price table, how records reach the ledger without holding a call up, how usage is read, and how a tenant's quotas are applied. It satisfies sections 7.5 and 7.6 of the [requirements](../requirements/system-requirements.md), and GW-API-9, GW-NFR-REL-3 and GW-NFR-PERF-4.

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations. Every number in this document is a proposal, to be confirmed against a prototype.

## 1. The path of a usage record

![The path of a usage record: the metering decorator, the recorder's bounded channel, the flush into the ledger with the quota counters in one transaction, the sinks, and the daily roll-up](images/usage-flow.svg)

*Figure 1. The path of a usage record.*

| # | Step | Where it runs | When it fails |
|---|---|---|---|
| 1 | `QuotaChatClient` admits the call or refuses it (section 9) | The caller's call | The call is refused (GW-SEC-9) |
| 2 | The call goes down the pipeline to the provider ([02](02-call-pipeline.md)) | The caller's call | A failure is still metered, if a provider was reached |
| 3 | `UsageMeteringChatClient` builds one `UsageRecord` for each model that was tried, and derives its cost (sections 2 to 4) | The caller's call | Never: metering reads what the response holds |
| 4 | It attaches a `ModelCallUsage` to the response (GW-API-9) | The caller's call | Never |
| 5 | It hands the record to `IUsageRecorder`, which puts it on a bounded channel (section 5) | The caller's call, for at most `MaxWait` | The record is dropped and counted. The call is not affected (GW-USE-5) |
| 6 | `UsageFlushService` takes a batch from the channel and calls `IUsageLedger.AppendAsync` once for each tenant in it. The records and the tenant's quota counters are written in one transaction (section 6) | A background service | The append is retried. After the retries the records are dropped and counted |
| 7 | The batch is handed to each registered `IUsageSink` (section 8) | One queue and one task for each sink | The batch is dropped for that sink and counted (GW-USE-8) |
| 8 | `UsageRollupService` fills `usage_daily` every hour (section 7) | A background service, one instance at a time | The next run covers the same records |

Steps 1 to 5 are in the caller's call, and none of them performs I/O in the usual case. Steps 6 to 8 are behind the channel. A ledger that is slow or down therefore never slows a model call beyond `MaxWait`.

The embedding and reranking pipelines have the same steps, with `QuotaEmbeddingGenerator` and `UsageMeteringEmbeddingGenerator`, and with `QuotaReranker` and `UsageMeteringReranker` ([02](02-call-pipeline.md), sections 9 and 10).

## 2. The usage record

```csharp
namespace Prism.Gateway.Usage;

public sealed record UsageRecord
{
    public required string Id { get; init; }                  // a version 7 UUID, made by the metering decorator
    public required string Tenant { get; init; }
    public required ModelKind Kind { get; init; }             // chat, embedding or rerank
    public required string Connection { get; init; }
    public required string Provider { get; init; }            // the provider's id, such as "anthropic"
    public required string Model { get; init; }
    public long InputTokens { get; init; }                    // every input token, the two cache counts included
    public long OutputTokens { get; init; }                   // every output token, reasoning included
    public long CachedInputTokens { get; init; }              // the part of the input that was read from the provider's cache
    public long CacheWriteTokens { get; init; }               // the part of the input that was written to it
    public long ReasoningTokens { get; init; }                // the part of the output that was reasoning
    public long Units { get; init; }                          // a reranker: the documents that were scored; otherwise 0
    public decimal? Cost { get; init; }                       // null when the model has no price
    public string? Currency { get; init; }                    // null when Cost is null
    public string? PriceVersion { get; init; }                // the version of the price table in effect
    public required UsageOutcome Outcome { get; init; }
    public string? ErrorCode { get; init; }                   // the stable code of the failure, such as "model.timeout"
    public required int Attempts { get; init; }               // attempts that were sent to the provider
    public required TimeSpan Duration { get; init; }          // from the start of the call to its end, backoff included
    public required DateTimeOffset OccurredAt { get; init; }  // when the call ended, in UTC, from the host's TimeProvider
    public required string Feature { get; init; }
    public required ModelLane Lane { get; init; }
    public ModelCallTags Tags { get; init; } = ModelCallTags.None;
    public string? TraceId { get; init; }                     // the trace of the call, in its 32-character form
}

public enum UsageOutcome { Succeeded, Failed, Cancelled, FailedOver }
```

| Rule | Detail |
|---|---|
| What a record has (GW-USE-1) | The tenant, the kind of model, the connection, the provider and the model, the five token counts that the provider reported, the outcome, the number of attempts, the duration, the feature, the lane and the tags. The cost, its currency and the price version are added by the gateway (GW-USE-2, GW-USE-3) |
| No content (GW-USE-6) | A record holds no prompt, no response, no tool argument and no error message. It has no field that could hold one. A failure is stored as its code |
| Tags are identifiers | A tag is at most 128 characters. `ModelCallTags.Extra` holds at most 16 entries, with keys of at most 64 characters. A request that exceeds a limit is refused when the client is asked for. The limits keep content out of a tag and keep a row small |
| The token counts are normalised | `InputTokens` is the whole input and `OutputTokens` the whole output. The cache counts are parts of the input, and `ReasoningTokens` is a part of the output. Providers report these differently, and each provider package delivers them in this form ([03](03-providers-and-catalogue.md)) |
| Counts are the provider's | The gateway records what the provider reported. A count that the provider did not report is 0. The approximate token counter is never a source for a record |
| The time is the end of the call | `OccurredAt` decides the day and the month that a record counts in. A call that starts before midnight UTC and ends after it counts in the new day |
| Immutable | A record is never changed after it is built. The one exception is forgetting, which clears tags (section 11) |

## 3. Metering

`UsageMeteringChatClient` is decorator 3 of the chat pipeline. It is made for each request, and with a route there is one for each model of the route, beneath `FallbackChatClient`.

| Case | What the decorator reads |
|---|---|
| A response | `ChatResponse.Usage`: the input, output, cached-input and reasoning counts of `UsageDetails`. The cache-write count is read from `UsageDetails.AdditionalCounts` under the key `GatewayKeys.CacheWriteTokens`, which a provider package fills where its provider reports one |
| A stream | It forwards each update first (GW-API-6). It then adds up the `UsageContent` items of the updates it has forwarded. The record is built when the stream ends, fails or is abandoned |
| Embeddings | `GeneratedEmbeddings.Usage`. A request that `BatchingEmbeddingGenerator` split into several provider requests is one call and one record, with the counts added up |
| Reranking | The tokens that the provider reported, if any, and the number of documents scored as `Units` (GW-PRV-11) |

| Outcome | When |
|---|---|
| `Succeeded` | The response was returned, or the stream was read to its end |
| `Failed` | The call ended with a `ModelException` after its retries, and no other model will be tried. A deadline that passed is one of these, with the code `model.timeout`: a deadline is never recorded as a cancellation |
| `FailedOver` | The call failed after its retries and `FallbackChatClient` goes on to the next model. The decorator knows this when it builds the record: it asks the fallback decorator whether another model follows ([02](02-call-pipeline.md), section 6) |
| `Cancelled` | The caller cancelled, or stopped reading a stream before its end |

| Rule | Detail |
|---|---|
| One record for each model that was tried (GW-USE-1) | A route of three models of which the third answered leaves three records: two `FailedOver` and one `Succeeded`. One record covers every attempt on its model, and `Attempts` says how many were sent. The count is kept on the context of the call, which `RetryChatClient` advances ([02](02-call-pipeline.md), section 2) |
| A call that never reached a provider makes no record | A request that was refused when the client was asked for; a call refused by a quota, or because its deadline had already passed; and a call that the gateway's own rate limit refused before any attempt was sent, which the limiter marks on the context of the call. No attempt was sent, and there is nothing to account for. These are counted by metrics: `prism.gateway.quota.refusals` and `prism.gateway.ratelimit.refusals` |
| A failed call | Its record holds the tokens that were reported before the failure, which is usually none. A provider may charge for a call that failed. The ledger cannot know that, which is one reason that cost is an estimate |
| A cut-off stream | Is a failure with the code `model.bad_response`. Its record has the outcome `Failed` and the counts that had arrived |
| Metering never fails a call | The decorator catches nothing of the call's own. Its own work is arithmetic on values that it holds, and the hand-off of section 5 cannot throw |

**What the caller receives (GW-API-9).** The decorator of the model that answered builds a `ModelCallUsage` ([01](01-solution-structure-and-contracts.md), section 4) from its record: the model, the attempts, the five token counts, the cost with its currency and price version, and the duration.

| Case | How it is attached |
|---|---|
| A response | `ChatResponse.AdditionalProperties[GatewayKeys.Usage]`. `response.GetGatewayUsage()` reads it |
| A stream | The decorator cannot know which update is the last until the stream ends. It therefore adds one final update with no content, which carries the entry. A consumer that ignores it loses nothing of the response |
| Embeddings | `GeneratedEmbeddings.AdditionalProperties`, under the same key |
| Reranking | `RerankResponse.GatewayUsage` ([02](02-call-pipeline.md), section 10) |
| After a fallback | `FallbackChatClient` replaces the entry with a copy whose `FailedOver` names the models that were tried before |
| A failure | Nothing is attached, because there is no response. The record still reaches the ledger. Every `ModelException` names its model |

The caller receives its usage whether or not the record reaches the ledger. Prism-Agents commits what it receives with its step, so a run's totals do not depend on the recorder.

## 4. Prices and cost

**The price table (GW-USE-2).**

```json
{
  "Prism": { "Gateway": {
    "Currency": "USD",
    "Prices": {
      "anthropic/claude-sonnet-5-5": { "InputPerMillion": 3.00, "OutputPerMillion": 15.00, "CachedInputPerMillion": 0.30, "CacheWritePerMillion": 3.75 },
      "openai/text-embedding-3-small": { "InputPerMillion": 0.02 },
      "local/llama3.3": { "InputPerMillion": 0, "OutputPerMillion": 0 }
    }
  } }
}
```

| Aspect | Design |
|---|---|
| The key | The model reference, `connection/model`, under `Prism:Gateway:Prices`. A tenant that uses a deployment's connection with its own credential has the same entry. A tenant's own connection has a price only when the operator has added an entry under that connection's name |
| The fields | `InputPerMillion` is required. `OutputPerMillion` is required for a chat model. `CachedInputPerMillion`, `CacheWritePerMillion` and `PerThousandUnits` are optional. Each is a decimal that is not negative |
| A price that is not given | A missing cached-input or cache-write price falls back to the input price. A missing `PerThousandUnits` prices units at nothing. A missing `OutputPerMillion` is 0 for an embedding or a reranking model |
| Who edits it | The operator. It is configuration, read through `IOptionsMonitor`, so a change applies to the next call without a restart. No management operation changes a price, and a tenant's settings cannot ([06](06-tenancy-and-security.md), section 5) |
| A change is validated whole | A reloaded table with an invalid entry is rejected as a whole. The table in effect stays, and an error is logged that names the key and the fix. A call never fails on a malformed price |
| A change is audited | When a new table takes effect, the gateway writes the audit record `prices.change` with the old version, the new version and the keys that changed ([06](06-tenancy-and-security.md), section 10) |
| The currency | `Prism:Gateway:Currency`, `USD` by default, read at start-up. Every price and every cost is in it. The gateway converts nothing |
| No entry | The cost is null. Unknown is not the same as free: a null is shown as unknown, and is never added into a sum as zero (section 7). A model that is free has an entry with prices of 0, as the local model above |
| The figures above | Are an example of the shape. The packages ship no prices (ADR-018) |

**The formula.**

```text
uncached = max(0, InputTokens - CachedInputTokens - CacheWriteTokens)

cost = ( uncached          x InputPerMillion
       + CachedInputTokens x CachedInputPerMillion
       + CacheWriteTokens  x CacheWritePerMillion
       + OutputTokens      x OutputPerMillion ) / 1,000,000
       + Units x PerThousandUnits / 1,000
```

The result is a `decimal`, rounded half to even to six places. Reasoning tokens are output tokens and are priced as output.

**The price version (GW-USE-3).** The version is the first 16 hexadecimal characters of the SHA-256 of the table's canonical form: the currency, then every entry in the ordinal order of its key, each with its five prices in invariant format. It is computed once when a table takes effect. Every record states it, a record without a cost included, so a report can say which table produced a number. The gateway logs each version with the number of its entries when it takes effect. The content of a version is in the operator's own configuration history.

**An estimate.** Cost is computed from reported tokens and a table that the operator keeps. A provider's invoice may differ, and invoicing is out of scope.

**Estimating before a call.** `IModelCatalogue.EstimateCost(model, inputTokens, outputTokens)` applies the input and the output price of the table in effect, and returns null when the model has no entry. It is for a consumer that budgets its own unit of work, as Prism-Agents does for a run. It reserves nothing and records nothing.

## 5. The recorder

```csharp
namespace Prism.Gateway.Usage;

public interface IUsageRecorder
{
    // Never throws, and never waits longer than MaxWait. Returns false when the record was dropped.
    ValueTask<bool> RecordAsync(UsageRecord record, CancellationToken ct);

    // What this process has accepted for the tenant and the tenant's counters do not yet show (section 9).
    PendingUsage GetPending(string tenant, DateTimeOffset now);

    // Appends everything that is waiting. Used by an ordered shutdown, by a tenant's deletion and by tests.
    Task FlushAsync(CancellationToken ct);
}

public readonly record struct PendingUsage(long TokensToday, long TokensThisMonth, decimal CostToday, decimal CostThisMonth);
```

The default recorder is a bounded channel and a hosted service, `UsageFlushService`.

| Aspect | Design |
|---|---|
| The channel | A bounded channel of `Capacity` records. Writing to it takes no lock that another call holds for long, and performs no I/O |
| When the channel is full | `RecordAsync` waits for room for at most `MaxWait`. When no room appears, the record is dropped: `prism.gateway.usage.dropped` is incremented with the reason `channel_full`, and a warning is logged, at most once a minute. The call returns as if nothing had happened (GW-USE-5) |
| A flush | Begins when `BatchSize` records are waiting, or when the oldest waiting record is `FlushInterval` old. It takes up to `BatchSize` records, groups them by tenant, and calls `IUsageLedger.AppendAsync` for each tenant. While more than `BatchSize` records wait, flushes follow one another without a pause |
| A failed append | The records stay in the service and the append is tried again, with a delay that doubles from one second to thirty. After `AppendRetries` tries they are dropped, with the reason `ledger_failed`, and an error is logged. An append is idempotent (section 6), so a retry cannot count a record twice |
| After the append | The batch is handed to the sinks once, whether or not the append succeeded, so that an outage of the ledger does not also silence the sinks (section 8) |
| Pending amounts | The recorder keeps, for each tenant, the tokens and the cost of the records it has accepted and whose flush the tenant's quota entry has not yet seen. Section 9 says when an amount leaves it |
| Duration | Each flush is measured in `prism.gateway.usage.flush.duration` |

**The guarantee (GW-NFR-REL-3, GW-USE-5).**

| Event | What is lost |
|---|---|
| An ordered shutdown | Nothing. The final flush runs in `IHostedLifecycleService.StoppedAsync`, which the host calls after every hosted service has stopped, so the calls of a web server or of a worker have ended and their records are in the channel. It appends everything that waits, within `ShutdownTimeout`. A record that arrives after it is dropped with the reason `shutdown` |
| A process that stops without warning | The records that had not been appended: those of at most the last `FlushInterval`, two seconds by default, and those of an append that was in flight. This holds while the ledger accepts appends |
| A ledger that cannot be reached | Records wait in memory for the retries, and a stop without warning in that time loses them as well. After the retries they are dropped. Each loss is counted, and the store's health check reports the failing ledger ([07](07-hosting-observability-and-operations.md)) |
| A channel that is full | The records that found no room within `MaxWait`. Each is counted |

Recording usage never fails a call, and delays it by at most `MaxWait`. A record that could not be written is counted and logged. A caller that needs an exact figure for its own work has it in `ModelCallUsage`. Open question 4 of the requirements asks whether this trade is acceptable; ADR-010 records the alternative, a write before every call returns, and why it was not taken.

| Key under `Prism:Gateway:Usage` | Meaning | Default |
|---|---|---|
| `Capacity` | Records that the channel holds | 10,000 |
| `BatchSize` | Records in one flush | 100 |
| `FlushInterval` | The longest time a record waits for a flush | 2 s |
| `MaxWait` | The longest time a call waits for room in the channel | 50 ms |
| `AppendRetries` | Tries of a failed append before its records are dropped | 5 |
| `FlushConcurrency` | Appends of different tenants that one flush runs at a time | 4 |
| `ShutdownTimeout` | The time allowed for the final flush | 10 s |
| `SinkRetries`, `SinkTimeout` | Section 8 | 3, 10 s |
| `RollupInterval`, `RollupLookback` | Section 7 | 1 h, 48 h |
| `RetentionMonths`, `MinRetentionDays`, `DailyRetentionMonths` | Section 11 | 13, 35, 36 |

## 6. The ledger

A deployment has one ledger. Every product that uses the gateway writes to it through the one registration that a process has, and all processes of a deployment write to the same schema, so a tenant's usage is in one place whichever product made the call (GW-USE-4, decision G7).

`IUsageLedger` is specified with its members in [05](05-data-design.md), section 3. This section states what the recorder relies on.

| Rule | Detail |
|---|---|
| One call, one tenant | `AppendAsync(tenant, records, ct)` takes the records of one tenant. Every record must name that tenant, or the call is refused before anything is written |
| One transaction | An append writes the records and adds their amounts to the tenant's quota counters in one transaction: the four counters of the day and of the month that each record's `OccurredAt` falls in (section 9). Both are written or neither is. A counter can therefore never show usage that the ledger lacks |
| Idempotent by record id | A record whose id the ledger already holds is skipped, and its amounts are not added again. The counters are increased by the records that were in fact inserted, in the same statement. A flush that is retried after a lost acknowledgement changes nothing |
| What the counters add | Tokens: `InputTokens + OutputTokens`. Cost: `Cost`, where it is not null. Every outcome counts: a failed call that reported tokens spent them |
| Order | Records of one tenant are appended in the order they were recorded. Nothing depends on the order between tenants |
| Tenants do not wait for one another | A transaction touches the rows of one tenant. A tenant that fills the channel slows its own flushes and nobody else's counters |
| Append-only | No operation changes a record's amounts, model, time or outcome. The ledger offers two changes only: clearing tags (section 11) and removing records (sections 11 and [05](05-data-design.md), section 8) |

## 7. Reading usage

Usage is read by tenant, period, model, feature and tag, as records and as sums (GW-USE-7). `IUsageReader` is the service that a caller reaches. It takes the caller first, checks a permission through `IGatewayAuthorizer`, and then reads through the ledger ([06](06-tenancy-and-security.md), section 5).

```csharp
namespace Prism.Gateway.Management;

public interface IUsageReader
{
    ValueTask<UsagePage> QueryAsync(ClaimsPrincipal caller, string tenant, UsageQuery query, CancellationToken ct);
    ValueTask<IReadOnlyList<UsageSum>> SumAsync(ClaimsPrincipal caller, string tenant, UsageSumQuery query, CancellationToken ct);
    ValueTask<IReadOnlyList<UsageSum>> SumAllTenantsAsync(ClaimsPrincipal caller, UsageSumQuery query, CancellationToken ct);
}

// The query types below are in the namespace Prism.Gateway.Usage. The ledger takes the same ones.
public sealed record UsageFilter
{
    public required DateTimeOffset From { get; init; }               // inclusive
    public required DateTimeOffset To { get; init; }                 // exclusive
    public ModelKind? Kind { get; init; }
    public string? Connection { get; init; }
    public string? Model { get; init; }
    public string? Feature { get; init; }
    public UsageOutcome? Outcome { get; init; }
    public ModelCallTags Tags { get; init; } = ModelCallTags.None;   // every tag that is set must match
}

public sealed record UsageQuery(UsageFilter Filter)
{
    public int PageSize { get; init; } = 100;                        // at most 1,000
    public string? Cursor { get; init; }                             // NextCursor of the page before
}
public sealed record UsagePage(IReadOnlyList<UsageRecord> Records, string? NextCursor);

public sealed record UsageSumQuery(UsageFilter Filter, IReadOnlyList<UsageDimension> GroupBy);
public enum UsageDimension { Tenant, Day, Kind, Connection, Model, Feature, Outcome, User, Session, Run, Agent, Resource }

public sealed record UsageSum
{
    public required IReadOnlyDictionary<UsageDimension, string> Group { get; init; }
    public long Calls { get; init; }
    public long Attempts { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CachedInputTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long ReasoningTokens { get; init; }
    public long Units { get; init; }
    public decimal? Cost { get; init; }                              // the sum of the costs that are known; null when none is
    public string? Currency { get; init; }
    public long UnpricedCalls { get; init; }                         // calls whose cost is unknown, and so not in Cost
    public TimeSpan Duration { get; init; }
}
```

| Aspect | Design |
|---|---|
| Records | Newest first, in keyset pages: the order is `OccurredAt` and then `Id`, both descending, and the cursor is the opaque form of the last pair. A page is stable while records are appended |
| Sums | One `UsageSum` for each group of the dimensions asked for. `Day` is the UTC day. `Tenant` is valid across tenants only |
| An unknown cost is never zero (GW-USE-2) | `Cost` adds up known costs alone. `UnpricedCalls` says how many calls are missing from it. A caller shows a sum whose `UnpricedCalls` is not 0 as a lower bound, and a sum whose `Cost` is null as unknown |
| Currencies are never added | A group whose records have two currencies is returned as two sums |
| Which table answers | A sum by day, kind, connection, model, feature or outcome reads `usage_daily` for every whole day that ended more than 24 hours ago and lies inside the span the roll-up covers, and `usage_records` for the rest. The covered span is in `rollup_state` (`first_since` to `covered_until`, [05](05-data-design.md), section 1), which the roll-up moves forward each time it runs. When a record of those days was recorded after the roll-up last ran (`recorded_at` at or after `covered_until`), the whole sum reads `usage_records`, since the roll-up has not seen it yet. A sum that groups or filters by a tag reads `usage_records` alone. `Prism:Gateway:Stores:PostgreSql:SumsFromRollup` (on by default) turns the roll-up off for reads |
| Limits | A sum that reads records covers at most 92 days in one query and reaches back no further than the retention period of records. A sum from the roll-up reaches back as far as the roll-up is kept |
| Permissions | `QueryAsync` and `SumAsync` need `gateway.usage.read` for the tenant. `SumAllTenantsAsync` needs `gateway.usage.read_all_tenants`, and each use of it is audited (GW-TEN-8). A record names users and sessions, which is why reading one is a permission and not a default |

**The daily roll-up.** `usage_daily` holds one row for a tenant, a day, a kind, a connection, a provider, a model, a feature, an outcome and a currency, with the sums of calls, attempts, tokens, units, cost and duration ([05](05-data-design.md), section 4). It carries no tag. Records without a cost form groups of their own, with an empty currency and a null cost.

| Aspect | Design |
|---|---|
| The service | `UsageRollupService`, a hosted service. It runs every `RollupInterval`. One instance of a deployment runs it at a time, under a PostgreSQL advisory lock |
| What a run does | It lists the pairs of tenant and day that have a record appended since the start of the run before, less one minute. For each pair, in that tenant's own transaction, it deletes the day's rows and inserts the day's groups again from `usage_records` |
| Idempotent | A day is recomputed whole, so running twice, or on two instances by mistake, gives the same rows |
| After a restart | A process that has not run the roll-up before looks back `RollupLookback`. An operator who needs older days recomputed raises that value for one start |
| Late records | A record can be appended minutes after its call, after a retried flush. The next run recomputes its day. That is why a read takes a day from the roll-up only 24 hours after the day ended, and why a read that finds a record recorded after the last run reads the records instead |
| Across tenants | The list of step one is read in the `system` scope, which reads and does not write. Every write is in one tenant's scope ([05](05-data-design.md), section 5) |
| When it fails | The error is logged and the next run covers the same records. No call depends on the roll-up |

## 8. Sinks

A host can receive every usage record in its own form (GW-USE-8).

```csharp
namespace Prism.Gateway.Hosting;

public interface IUsageSink
{
    string Name { get; }                                            // names the sink in metrics and logs
    ValueTask WriteAsync(IReadOnlyList<UsageRecord> batch, CancellationToken ct);
}
```

| Aspect | Design |
|---|---|
| Registration | `AddUsageSink<T>()`. Sinks accumulate: each registered sink receives every record |
| When | After the flush has appended a batch, or has failed to. With no store, straight from the channel (section 12) |
| Isolation | Each sink has a bounded queue of 100 batches and a task of its own. A sink that is slow delays neither the flush nor another sink |
| Time and retries | One `WriteAsync` is given `SinkTimeout`. A call that throws or times out is tried again, `SinkRetries` times, with a delay that doubles from one second |
| When it still fails, or its queue is full | The batch is dropped for that sink. `prism.gateway.usage.dropped` is incremented by the number of records, with the reason `sink_failed` and the sink's name. The ledger and the other sinks are unaffected |
| Guarantee | Best effort, and at most once from one process. A sink that needs every record reads the ledger |
| No content | A sink receives `UsageRecord`s, which hold none (GW-USE-6) |
| What it is for | A host's own report or billing feed. Prism-RAG registers one so that a workspace's usage report shows every call, and `RecordingUsageSink` of the testing package is one |

## 9. Quotas

A tenant can have quotas on tokens and on cost, in a day and in a month (GW-QTA-1). Periods are in UTC: a day starts at 00:00, and a month on its first day.

```csharp
namespace Prism.Gateway;

public sealed record TenantQuotas
{
    public static TenantQuotas None { get; } = new();
    public long? TokensPerDay { get; init; }                 // null: no limit from this source
    public long? TokensPerMonth { get; init; }
    public decimal? CostPerDay { get; init; }                // in the deployment's currency
    public decimal? CostPerMonth { get; init; }
}

public enum QuotaKind { TokensPerDay, TokensPerMonth, CostPerDay, CostPerMonth }

public sealed class QuotaExceededException : ModelException  // code "quota.exceeded"
{
    public QuotaKind Quota { get; }
    public decimal Limit { get; }
    public decimal Used { get; }
    public DateTimeOffset ResetsAt { get; }                   // the start of the next period; RetryAfter is the time until then
}
```

### 9.1 Where a limit comes from

| Source | Set by | Kept in |
|---|---|---|
| The deployment's default | The operator, under `Prism:Gateway:Quotas:Defaults` | Configuration |
| The operator's assignment for one tenant | `IGatewayAdministration.UpdateQuotasAsync`, which needs `gateway.settings.write` | The table `quotas`, through `IQuotaStore` |
| The tenant's own cap | `TenantModelSettings.Quotas` | The tenant's settings |

| Rule | Detail |
|---|---|
| The effective limit | For each of the four kinds: the assignment, or the default where the tenant has no assignment for that kind; and then the lower of that and the tenant's own cap. A kind with no value from any source has no limit |
| An assignment replaces a default | It can be higher or lower. A tenant is exempted from a default by an assignment with a higher value |
| A tenant can only lower | Its own cap is a tenant setting, so it follows the narrowing rule: it never raises what the operator gave ([06](06-tenancy-and-security.md), section 2) |
| A limit of 0 | Refuses every call |
| A cost quota needs prices | When a cost quota is set, every model that the tenant may use must have an entry in the price table, or the write is refused with `GatewayConfigurationException` and the names of the models that have none (ADR-018). A model that is free has an entry with prices of 0 |
| A change | Takes effect within `MaxStaleness`, with the next read of the tenant's counters. It is audited as `quota.change` |

### 9.2 Admission

`QuotaChatClient` is the outermost decorator. It checks before every call that is made through the client, and before anything is sent (GW-QTA-2).

| # | Step |
|---|---|
| 1 | Find the tenant's quota entry in the process: its assigned limits, its four counters, and the time they were read |
| 2 | An entry that is absent, older than `MaxStaleness`, or from a period that has ended is read again: `IQuotaStore.GetUsageAsync(tenant, now)`, one round trip, within `ReadTimeout`. One read runs for a tenant at a time, and other calls of that tenant wait for the same read |
| 3 | An entry older than half of `MaxStaleness` starts the same read in the background, and the call goes on with the entry it has. A tenant with steady traffic therefore never waits for a read |
| 4 | When the read of step 2 fails or times out, the call is refused with `GatewayUnavailableException`, code `gateway.unavailable`. A retry can succeed. An entry older than `MaxStaleness` is never used (GW-SEC-9) |
| 5 | Work out the effective limits (section 9.1), with the tenant's settings |
| 6 | When the tenant has a cost quota and a model of the resolved route has no price, the call is refused with `ModelNotPermittedException`: the quota could not be evaluated for that call. Prices and permissions change after a quota is set, so the check of section 9.1 is repeated here |
| 7 | For each kind with a limit: the use is the counter of the entry plus what `IUsageRecorder.GetPending` reports for this process. When the use has reached the limit, the call is refused (section 9.3) |
| 8 | Otherwise the call is admitted. Nothing is reserved |

| Rule | Detail |
|---|---|
| The staleness bound | A counter that the check uses was read from the store at most `MaxStaleness` ago, 5 seconds by default |
| The local amount | This process's own records are counted exactly once: in the pending amount until they are in a counter that the process has read, and in the counter afterwards. A record's amount leaves the pending amount when the tenant's counters are next read after the flush that appended it has committed, not when it is flushed. Pending amounts are kept only while an enabled quota gate is registered; otherwise a record leaves at commit, since nothing would read the counters to acknowledge it. A record that was dropped leaves at once, and is then counted nowhere but in `prism.gateway.usage.dropped` |
| No estimate of the call | The check compares what has been used with the limit. It does not guess what the call will use. The last call that is admitted can therefore pass the limit by its own size |
| An admitted call is finished and counted (GW-QTA-2) | A call is never cut off for a quota, and a stream is never ended for one. Its usage is recorded and counted like any other, also when it takes the tenant past its limit |
| The deadline | A call whose deadline has already passed is refused before step 1, with `model.timeout`, and nothing beneath is entered ([02](02-call-pipeline.md), section 7) |
| Embeddings and reranking | `QuotaEmbeddingGenerator` and `QuotaReranker` apply the same steps |
| Other tenants (GW-QTA-1) | Unaffected. The entry, the read, the counters and their rows are the tenant's own. A tenant at its limit costs another tenant nothing |
| Every product counts (GW-QTA-4) | A counter is keyed by the tenant and the period, and by nothing else: not by the product, the feature or the process. The calls of Prism-Agents, Prism-RAG and Prism AI Workflow for one tenant add to the same four counters through the one ledger, in one process or in several |

### 9.3 The refusal

| Aspect | Design |
|---|---|
| The exception | `QuotaExceededException`, code `quota.exceeded`. It names the quota, the limit, the use and the start of the next period. `Retryable` is true and `RetryAfter` is the time until that start |
| Which quota | When several are used up, the one whose period ends last, so that the retry time is true |
| No record | The call reached no provider, so it has no usage record (section 3). `prism.gateway.quota.refusals` is incremented, by quota |
| Lanes | A background call does not wait for the next period. Both lanes are refused alike |
| Fallback | No other model is tried. The quota is the tenant's, not the model's |
| A consumer | Prism-Agents ends the run with the code unchanged. A caller over HTTP receives the status 429 with the retry time ([07](07-hosting-observability-and-operations.md)) |

### 9.4 Several instances

Quota counters are shared through the store, so every instance applies one limit (GW-NFR-SCL-1). The check is not exact. This table states by how much a tenant can pass a limit, and why that is bounded.

| What an instance cannot yet see | Bound |
|---|---|
| Calls in flight on any instance, admitted before the limit showed | The tenant's concurrent calls, each of at most the size of one call. A rate limit on the connection bounds how fast they start ([02](02-call-pipeline.md)) |
| What another instance has recorded and not yet flushed | That instance's usage of at most `FlushInterval`, 2 seconds |
| What another instance has flushed since this one read | Usage of at most `MaxStaleness`, 5 seconds |

An instance therefore refuses a tenant at most `FlushInterval` plus `MaxStaleness`, 7 seconds by default, after the tenant's recorded use reached the limit, and the overshoot is what the tenant spent on the other instances in that time, plus its calls in flight. In a single instance the two last rows are zero, because the local amount is exact.

The exact alternative is a reservation written to the database before each call. It puts a round trip, and a lock on one hot row for each tenant, into every model call. ADR-011 records why it was not taken. A quota is a cap on spend with a stated tolerance, not a ledger entry.

| Key under `Prism:Gateway:Quotas` | Meaning | Default |
|---|---|---|
| `Enabled` | Puts the quota decorators in the pipelines. Needs a store | true when a store is registered |
| `MaxStaleness` | The oldest counters that a check may use | 5 s |
| `ReadTimeout` | The time allowed for one read of a tenant's counters | 2 s |
| `WarningShare` | Section 10 | 0.8 |
| `Defaults:TokensPerDay`, `:TokensPerMonth`, `:CostPerDay`, `:CostPerMonth` | The deployment's default limits | none |

With quotas enabled, a store that cannot be read refuses calls once the entries are older than `MaxStaleness`: that is what failing closed means here ([06](06-tenancy-and-security.md), section 11). A deployment that wants no quota at all sets `Enabled` to false, and its calls then never read the store.

## 10. Warnings

A warning is raised once in a period when a tenant passes a share of a quota (GW-QTA-3).

| Aspect | Design |
|---|---|
| The share | `Prism:Gateway:Quotas:WarningShare`, 0.8 by default: 80% of the effective limit |
| When it is found | After a read of a tenant's counters (section 9.2, steps 2 and 3), for each kind whose counter has reached the share and whose period has no warning yet |
| Once in a period, across instances | The instance calls `IQuotaStore.MarkWarnedAsync(tenant, kind, periodStart, now)`. The store sets the mark only where none is set, and answers true to one caller. That instance raises the warning. The others do nothing |
| The warning | A log record at warning level with the tenant, the quota, the limit and the use, under a stable event id; and `prism.gateway.quota.warnings` incremented, by quota. An operator alerts on the metric |
| Not on the call path | The mark is written in the background. The call that caused the read does not wait for it. A mark that could not be written is tried again after the next read |
| A limit that changes | The mark stays for the period. A limit that is raised and passed again raises no second warning in the same period |

## 11. Retention and forgetting

**Retention (GW-USE-9).** Usage records have a retention period that is set for the deployment. A tenant's period can be shorter.

| Data | Period | Set by | Removed by |
|---|---|---|---|
| Usage records | `Prism:Gateway:Usage:RetentionMonths`, 13 by default | The operator | The command `prism-gateway usage purge`. Given the owner role's connection (`--connection`), it first drops the monthly partitions wholly past the period; then it purges tenant by tenant. There is no retention service that runs by itself: the operator's scheduler runs the command |
| Usage records of one tenant | `TenantModelSettings.RetentionDays`: at least `MinRetentionDays`, 35 by default, and at most the deployment's period | A caller with `gateway.settings.write` | The same command, for that tenant alone, through `IUsageLedger.PurgeAsync`, by deleting rows |
| The daily roll-up | `Prism:Gateway:Usage:DailyRetentionMonths`, 36 by default | The operator | The same command, tenant by tenant |
| Quota counters | As usage records | — | The same command |

| Rule | Detail |
|---|---|
| A lower bound | `MinRetentionDays` exists so that an operator who bills from the ledger has every record for at least one billing period, whatever a tenant sets |
| The roll-up is kept longer | It holds sums and no tag: nothing in it names a user, a session or a run. It is the tenant's account for past periods |
| The command is the operator's to schedule | It is safe to run at any time and to run twice. [05](05-data-design.md), section 8 specifies what it does in the database |

**Forgetting.** A product must be able to honour the deletion of a session, or of a user's data, while the tenant's accounts stay whole. A usage record holds no content, so what links it to a person is its tags.

```csharp
public sealed record UsageTagFilter                           // at least one value must be set; all that are set must match
{
    public string? UserId { get; init; }
    public string? SessionId { get; init; }
    public string? RunId { get; init; }
}

// on IUsageLedger:
ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct);   // returns the records changed
```

| Aspect | Design |
|---|---|
| What is cleared | On every matching record of the tenant: the user, the session and the run, the extra tags, which the gateway cannot interpret, and the trace id, which would link the record to spans that name the session |
| What stays | The amounts, the model, the time, the feature, the agent and the outcome. The tenant's sums, counters and roll-up do not change |
| Who calls it | A product's own code, as part of a deletion that it has authorised and audited itself. Prism-Agents calls it when a session is deleted and when a user's data is deleted. It is a member of a store interface and takes no caller |
| Idempotent | A second call changes nothing. A deletion that survives a restart can call it again |
| Its limit | It reaches the records that are in the ledger. A product calls it after the calls it concerns have ended, so that their records have been flushed. Copies that a sink has already received are the sink owner's to clear |

A tenant's deletion and export are specified in [05](05-data-design.md), section 8, and in [06](06-tenancy-and-security.md), section 4.

## 12. With no store

A host that needs no ledger runs the gateway with no store at all: `WithoutStores()` on the builder (GW-STO-5).

| Works | Detail |
|---|---|
| Every call | The pipelines are the same, less the quota decorators |
| Usage for the caller | `ModelCallUsage` on every response, with cost (GW-API-9) |
| Sinks | The flush takes batches from the channel and hands them straight to the registered sinks. With no sink either, the recorder is a no-op |
| Telemetry | The token and cost metrics, and the spans |
| Tenant policy | From the deployment's configuration and from a host's `IConnectionSource` |

| Does not work | What happens |
|---|---|
| Quotas | They are off. A deployment that configures a quota default with no store is refused at start-up, and the error names the key and the two ways out: register a store, or remove the quota (GW-EXT-5) |
| Reading usage | `IUsageReader` refuses every call with `GatewayConfigurationException` |
| Writing a tenant's settings or quotas | `IGatewayAdministration` refuses in the same way |
| Forgetting and retention | There is nothing to clear and nothing to keep |

The in-memory stores are a different case: they are stores, and everything works with them, within one process ([05](05-data-design.md), section 7).

## 13. A time budget

GW-NFR-PERF-4 allows recording usage 1 ms of a call at the 95th percentile, with the PostgreSQL store, on the reference deployment that the test plan defines ([10](10-test-strategy-and-conformance.md)).

| Part of a call | Round trips | Budget at the 95th percentile |
|---|---|---|
| The quota check, from an entry in the process | 0 | 0.05 ms |
| Build the record and derive its cost | 0 | 0.10 ms |
| Attach `ModelCallUsage` | 0 | 0.02 ms |
| Hand the record to the recorder | 0 | 0.03 ms |
| **Total in the usual case** | **0** | **0.20 ms** |

These are the two rows that the pipeline's budget gives to the quota check and to the usage record ([02](02-call-pipeline.md), section 13). They are the same with the in-memory stores and with PostgreSQL, because neither is reached.

| Case outside the usual one | Cost | Why it stays outside the 95th percentile |
|---|---|---|
| The channel is full | A wait of at most `MaxWait`, 50 ms | It happens only while the ledger is down or slower than the arrival of records, with 10,000 records already waiting |
| The tenant's quota entry is older than `MaxStaleness` | One round trip, budgeted at 3 ms | A tenant with a call at least every 2.5 seconds is refreshed in the background. A tenant whose calls are further apart than `MaxStaleness` pays one read for each call, and the measurement reports such calls apart |

| Tactic | Detail |
|---|---|
| No I/O on the call path | The ledger is behind the channel. The database is touched by the flush, never by a call that records |
| One round trip for each tenant of a flush | The tenant setting, the insert of the records and the update of the counters travel as one batch ([05](05-data-design.md), section 9) |
| Tenants are flushed side by side | A flush runs the appends of different tenants `FlushConcurrency` at a time, so a batch that holds many tenants does not queue behind itself |
| Sums are prepared | Reports read the roll-up, so a report does not compete with appends for the newest partition |
