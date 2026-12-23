# Usage, cost and quotas

Requirements: section 7.5, `GW-USE-*`, `GW-QTA-*`. Design 04.

## A usage record for every call

Every call makes one usage record for each model it tried, whether it succeeded, failed or was cancelled. A record holds:

- Tenant, feature, lane and the caller's tags (run, session, user, agent, step, resource).
- Connection and model, attempts, outcome and error code.
- Input, output, cached-input, cache-write and reasoning tokens. Cache counts are part of the input; reasoning is part of the output.
- Cost, currency and price version.
- Duration, time and trace id.

A record never holds content or a credential.

The record's figures are also attached to the response: `response.GetGatewayUsage()`, or the last update of a stream.

## Cost

Prices are configured per million tokens:

```json
"Currency": "USD",
"Prices": {
  "anthropic/claude-sonnet-5-5": { "InputPerMillion": 3.0, "OutputPerMillion": 15.0, "CachedInputPerMillion": 0.3, "CacheWritePerMillion": 3.75 },
  "openai/text-embedding-3-small": { "InputPerMillion": 0.02 }
}
```

Cached input and cache writes fall back to the input price. A model with no price has an **unknown** cost, not zero: sums leave it out and count it. Every record states the version of the price table it was costed with. See [operations](../operations.md#changing-prices) for changing prices.

## Where records go

```mermaid
flowchart LR
  call[A call] --> rec[The recorder: a bounded channel]
  rec --> ledger[The ledger: IUsageLedger]
  rec --> sinks[Usage sinks: IUsageSink]
  ledger --> counters[Quota counters]
```

- **The recorder** batches records (`Usage:BatchSize` 100, `Usage:FlushInterval` 2 s). A call waits at most `Usage:MaxWait` (50 ms) for room in the channel. When the channel stays full, the record is dropped, counted in `prism.gateway.usage.dropped` and logged. The call is not failed.
- **The ledger** appends idempotently, by record id, and moves the tenant's quota counters in the same transaction. A failed append is retried (`Usage:AppendRetries`).
- **Sinks** (`AddUsageSink<T>()`) get every batch. Use one for a billing system or a data lake. A sink that fails or is slow does not hold up the ledger or calls.
- **With no store** (`WithoutStores()`), there is no ledger and no quotas, and sinks get every record.

## Reading usage

`IUsageReader` reads usage for a management caller:

- `QueryAsync`: records, with filters and stable keyset pages.
- `SumAsync`: sums by dimensions.
- `SumAllTenantsAsync`: sums across tenants, which needs its own permission and is audited.

The command line has `prism-gateway usage report`, and HTTP has `/manage/.../usage`.

## Quotas

A tenant has up to four quotas:

- `TokensPerDay` and `TokensPerMonth`.
- `CostPerDay` and `CostPerMonth`, in the deployment's currency.

Periods are UTC days and months. The limit of each is the lowest of the deployment's defaults, the limit set through management, and the tenant's own cap.

| When | What happens |
|---|---|
| Below `Quotas:WarningShare` (0.8) of a limit | Nothing |
| At the warning share | One warning per limit and period: log event 3001, `prism.gateway.quota.warnings` |
| At the limit | The call is refused with `quota.exceeded` (`QuotaExceededException`, with `RetryAfter` until the period resets) |
| Counters cannot be read in `Quotas:ReadTimeout` (2 s), and the cached entry is older than `Quotas:MaxStaleness` (5 s) | The call is refused with `gateway.unavailable` |
| A cost quota is set, and the model has no price | The call is refused with `model.not_permitted` |

Quotas are on when a store is registered (`Quotas:Enabled` null), and can be switched off. The check uses counters up to `MaxStaleness` old. A tenant can therefore overshoot by the calls that start in that window and those in flight. Quotas are shared by every process and product on the same database.

## Retention and forgetting

- **Retention.** Records are kept `Usage:RetentionMonths` (13), and the daily roll-up `Usage:DailyRetentionMonths` (36). A tenant may shorten its own retention, down to `Usage:MinRetentionDays` (35).
- **Forgetting a user.** `RemoveTags` clears the tags of matching records, for example to forget a user, and leaves the counts and sums unchanged.
