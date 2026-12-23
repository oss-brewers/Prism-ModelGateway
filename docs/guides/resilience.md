# Resilience

Requirements: section 7.4, `GW-RES-*`. Design 02.

## The chat pipeline

A chat client from the gateway is a chain of decorators, from the outside in:

| # | Decorator | Present | Does |
|---|---|---|---|
| 1 | `QuotaChatClient` | always | Refuses once the deadline has passed or the tenant's quota is used up. Opens the span `prism.gateway.call` |
| 2 | `FallbackChatClient` | a route of more than one model | Tries the next model after a passable failure |
| 3 | `UsageMeteringChatClient` | one per model | Checks capabilities, makes the usage record, attaches `ModelCallUsage` |
| 4 | `RetryChatClient` | always | Retries a provider's failure within the policy |
| 5 | `RedactionChatClient` | `Redaction:Outbound` | Rewrites outbound text through the redactor |
| 6 | `OpenTelemetryChatClient` | always | The span of an attempt (Microsoft.Extensions.AI) |
| 7 | `ModelMetadataChatClient` | always | Names the model, adds tags, raises a cut-off stream |
| 8 | `RateLimitingChatClient` | a rate limit is set | Admits requests and tokens per tenant and connection |
| 9 | The provider's client | always | — |

Decorators 4 to 9 are cached with the provider's client. Decorators 1 to 3 are made for each request.

- **Embeddings:** Quota → Metering → Retry → Telemetry → Metadata → Rate limit → Batching → provider.
- **Rerank:** Quota → Metering → Retry → Rate limit → provider.

## Retry

Only three provider failures are retried: `model.rate_limited`, `model.timeout` and `model.unavailable`. A refusal by the gateway itself (quota, guard, an unreadable store) says `Retryable` to you, for a later call, but is not retried inside the call.

| Setting | Default | Meaning |
|---|---|---|
| `Retry:MaxAttempts` | 4 | The first attempt and the retries, from 1 to 10 |
| `Retry:BaseDelay` | 1 s | The base of exponential backoff, with jitter |
| `Retry:MaxDelay` | 30 s | The largest computed delay |
| `Retry:AttemptTimeout` | 120 s | One attempt |
| `Retry:TotalTimeout` | 180 s | All attempts on one model, with the delays. Waits for the rate limit are added |

A provider's `Retry-After` is honoured. The settings can be overridden per connection (`Connections:<name>:Retry`). A stream is never retried after its first update.

## Fallback

A chat call falls back to the next model of its route, or of `ModelRequest.Fallbacks`, when a model fails after its retries with `model.rate_limited`, `model.timeout` or `model.unavailable`. It never falls back:

- After the first update of a stream has reached you.
- On a bad request, an authentication failure or a capability failure, because the next model would fail the same way or differently in a way you should see.
- Once the deadline has passed.

An embedding call never falls back. `ModelCallUsage.FailedOver` lists the models that were tried and failed, and each has its own usage record.

## Deadlines

`ModelRequest.Deadline` bounds the whole request, across retries and fallbacks. An attempt ends at the earlier of its own timeout and the deadline. A call that reaches the deadline fails with `model.timeout`, and no attempt starts after it. Over HTTP, `X-Prism-Timeout-Ms` sets the deadline, capped at `Server:MaxTimeout` (180 s).

## Rate limits and lanes

`RateLimits:Connections:<connection>:RequestsPerMinute` and `:TokensPerMinute` give each tenant a bucket per connection. A tenant's settings can lower its own. A bucket:

- Starts full and refills continuously.
- Is reconciled with the tokens a call really used.

The two lanes are admitted differently:

| Lane | Waits for the bucket | Then |
|---|---|---|
| `Interactive` | At most `RateLimits:InteractiveMaxWait` (2 s) | Refused with `model.rate_limited` |
| `Background` | Until the deadline, and always after waiting interactive calls | Refused at the deadline |

A call that sets no output limit reserves `RateLimits:OutputEstimate` (1024) output tokens. Rate limits are per process; see [operations](../operations.md#several-instances).

## Streams that are cut off

A stream that ends without its final event, after at least one update, raises `model.bad_response` (`ModelResponseException`). It does not end quietly, so a partial answer is never mistaken for a whole one.
