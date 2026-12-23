# 02 — Call Pipeline

> **Revised 2026-12-23:** section 3, the last update carries no message id, as probe P3 found on Microsoft.Extensions.AI 11.0.1 ([implementation/STATUS.md](../implementation/STATUS.md), section 4).

This document specifies what happens between a call on a client that Prism Gateway returned and the provider's answer: the chat, embedding and reranking pipelines, each decorator, streaming, parameters, retry, fallback, timeouts and the deadline, rate limiting with its lanes, and what a consumer's own decorators can rely on. It satisfies sections 7.1 and 7.4 of the [requirements](../requirements/system-requirements.md) (GW-API-3 to GW-API-8, GW-RES-1 to GW-RES-9), the batching of GW-PRV-9, GW-PRV-11, and GW-NFR-PERF-1 to GW-NFR-PERF-3.

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations.

How a request becomes a client is in [03](03-providers-and-catalogue.md). The usage record, cost and quotas are in [04](04-usage-cost-and-quotas.md). The numbers in this document are proposals to confirm against a prototype.

## 1. The chat pipeline

A chat model that the gateway returns is a chain of `IChatClient` decorators over a provider's client.

![The chat pipeline of Prism Gateway as a stack of chat-client decorators between a consumer and a provider's client: quota, fallback, usage metering, retry, redaction, telemetry, model metadata, rate limiting](images/chat-pipeline.svg)

*Figure 1. The chat pipeline, outermost first.*

| # | Decorator | Does | Made |
|---|---|---|---|
| 1 | `QuotaChatClient` | Refuses a call when the tenant's quota is used up (GW-QTA-1, GW-QTA-2), or when the deadline has already passed | per request |
| 2 | `FallbackChatClient` | Present only when the resolved route has more than one model. Tries the next model when the one before has failed for a reason that may pass (GW-RES-3) | per request |
| 3 | `UsageMeteringChatClient` | One for each model of the route. Makes one usage record for each model that was tried, and attaches `ModelCallUsage` to the response (GW-USE-1, GW-API-9) | per request |
| 4 | `RetryChatClient` | Retries a transient failure with backoff, within the timeouts and the deadline (GW-RES-1, GW-RES-2, GW-API-8). Applies the defaults of the connection and the model to the options (section 4) | cached |
| 5 | `RedactionChatClient` | Optional. Rewrites outbound text through the registered `IRedactor` (GW-SEC-6) | cached |
| 6 | `OpenTelemetryChatClient` | The one of `Microsoft.Extensions.AI`: a span and metrics for each attempt (GW-OBS-1) | cached |
| 7 | `ModelMetadataChatClient` | Names the provider and the model where a provider's client does not. Puts the tenant and the caller's tags on the span of the attempt | cached |
| 8 | `RateLimitingChatClient` | Optional. Requests and tokens a minute for one tenant on one connection, with lanes (GW-RES-5) | cached |
| 9 | The provider's client | The SDK's `IChatClient` under the package's error-mapping decorator ([03](03-providers-and-catalogue.md), section 1) | cached |

A consumer's own decorators sit above decorator 1 (section 11).

| Decorator | Is left out when |
|---|---|
| 2 | The route has one model |
| 5 | No `IRedactor` is registered, or redaction of outbound text is off ([06](06-tenancy-and-security.md)). It rewrites the text parts of outbound messages on a copy, and nothing else |
| 8 | Neither the deployment nor the tenant sets a limit for the connection (section 8) |

Decorator 1 is always present. In a host with no store it admits every call, because quotas are then off (GW-STO-5).

| Decision | Reason |
|---|---|
| Quota is outermost | A call that is refused reaches nothing beneath: no usage record, no span of an attempt, no reservation against a rate limit |
| Fallback is above metering | Each model that was tried gets a usage record of its own. The record of a model that was abandoned has the outcome `failed_over` |
| Metering is above retry | One record covers the attempts on one model, and states how many there were |
| Retry is above telemetry | Each attempt is a span of its own, with its own duration and error. A span over every attempt would hide the provider's latency behind the backoff |
| Redaction is above telemetry | A span that records content records what was sent, not what was meant to be sent. Prism-RAG's gateway has this order for the same reason |
| Redaction is beneath retry | It keeps no state of a call, so it can be cached. The price is that the text is rewritten again for each attempt |
| Model metadata is directly beneath telemetry | The telemetry decorator asks the client beneath it for the provider and the model. The span of the attempt is the current activity when decorator 7 is entered, which is how it adds its attributes |
| Rate limiting is innermost | Every attempt counts against the limit, a retry included |

Decorators 4 to 9 hold no state of a call. They are built once for a tenant, a connection, a model, a credential version and a content-capture choice, and cached by `ModelClientCache`. Decorators 1 to 3 carry the request (tenant, use, tags, deadline) and are made for each request. Every decorator forwards a streamed update before it does anything else with it (GW-API-6).

No decorator of the gateway invokes a tool. Prism-RAG's pipeline holds a `FunctionInvokingChatClient` for a call that carries tools. It is not extracted: the tool loop is the consumer's ([08](08-extraction-and-adoption.md)).

## 2. What is made per request and what is cached

`GetChatClientAsync` returns decorators 1 to 3 over parts that already exist. Asking for a client is therefore cheap enough to do for every call (GW-API-4).

| Part | Made | Holds | Lives |
|---|---|---|---|
| Decorators 1 to 3: the client of one request | For each request, by `IModelGateway` | The request, and the descriptors of the route | As long as the consumer keeps it |
| Decorators 4 to 9: the pipeline of one model | Once for a key, by `ModelClientCache` | The provider's client with its credential, and the policy of the connection and the model | Until its credential reaches its maximum age, or the tenant's settings change ([03](03-providers-and-catalogue.md), section 4) |
| The rate-limit buckets | Once for a tenant and a connection, by `RateLimiterRegistry` | Two balances | The process. A pipeline that is built again finds the same buckets |
| Pooled connections to an endpoint | By the transport ([03](03-providers-and-catalogue.md), section 4) | No credential | The process |

```csharp
namespace Prism.Gateway.Pipeline;                        // internal to the package PrismAI.Gateway

internal readonly record struct ModelClientKey(string Tenant, string Connection, string Model,
    string CredentialVersion, bool CaptureContent, ModelKind Kind);
```

| Rule | Detail |
|---|---|
| No I/O on the usual path | A request reads the tenant's effective settings, the route and the descriptors from caches in the process, finds the pipeline of the first model by its key, and allocates the per-request decorators: one `QuotaChatClient`, one `UsageMeteringChatClient` for each model, and a `FallbackChatClient` when there is more than one model. I/O happens only when a cache entry has expired |
| A per-request decorator holds no cached part | `UsageMeteringChatClient` takes its model's pipeline from the cache at the start of each call. A client that a consumer keeps for a long unit of work still gets a rotated credential, and a change of the tenant's settings, at its next call. The price is one lookup and two comparisons |
| A fallback model is prepared when it is needed | Descriptor, permission and capabilities are checked for every model of the route when the client is asked for. The credential and the pipeline of a fallback model are fetched when the model before it has failed, so that trouble with a model that is never used cannot refuse a request |
| The check of a call | Before a call enters the pipeline of a model, `UsageMeteringChatClient` checks what the call needs against what that model declares ([03](03-providers-and-catalogue.md), section 6). A call that is refused there has reached no provider and makes no usage record |
| The last resort for errors | `UsageMeteringChatClient` sees every failure of its model. An exception that is neither a `ModelException` nor the caller's cancellation is a defect of a provider package. It was not retried, the call is recorded as failed, and the exception is wrapped in `ModelResponseException` |
| The client can be shared | No decorator keeps the state of a call in a field. One client serves concurrent calls |
| Tags and the deadline are fixed | They belong to the request. A consumer whose tags or deadline change asks for a new client ([01](01-solution-structure-and-contracts.md), section 4) |
| Disposal | Disposing the client that was returned does nothing. The cache disposes a pipeline once it has been evicted and no call is using it |

**The context of a call.** Decorators 4 to 9 need three things that belong to a call and not to the cached pipeline: the lane, the deadline and the tags. `OpenTelemetryChatClient` stands between the gateway's own decorators and cannot pass a value on. The value is therefore ambient for the length of a call, in the way of `FunctionInvokingChatClient.CurrentContext`.

```csharp
internal sealed class ModelCallContext                   // one for each model that a call tries
{
    public static ModelCallContext? Current { get; }     // an AsyncLocal, set by UsageMeteringChatClient
    public required ModelUse Use { get; init; }          // feature, lane, tags
    public required ModelDescriptor Model { get; init; }
    public DateTimeOffset? Deadline { get; init; }
    public int Attempt { get; set; }                     // 1 for the first attempt
    public TimeSpan RateLimitWait { get; set; }          // what the attempts waited for the gateway's own limit
    public bool RefusedByRateLimit { get; set; }         // set by the limiter before it refuses (section 8)
    public void StartAttemptClock();                     // arms the timeout of the attempt in flight (section 5)
}
```

`UsageMeteringChatClient` sets `Current` before each entry into the pipeline beneath it, which in a stream means before it asks for each update. Nothing outside the package can read it, and a provider's client does not see it. It does not carry the tenant: decorators 4 to 9 are built for one tenant and know it, and a request without a tenant is refused before any of this exists ([01](01-solution-structure-and-contracts.md), section 4).

## 3. Streaming

A streamed response is forwarded update by update as it arrives. No layer of the gateway holds an update back (GW-API-6).

| Decorator | What it does with an update, after it has forwarded it | At the end of the stream |
|---|---|---|
| `QuotaChatClient` | Nothing | Nothing |
| `FallbackChatClient` | Notes that the first update has been delivered. From then on it only forwards | Nothing |
| `UsageMeteringChatClient` | Adds up the `UsageContent` items, and notes the time of the first update | Builds the usage record, hands it to the recorder, and yields one more update (below) |
| `RetryChatClient` | Its part ends with the first update: there is no retry after it | Nothing |
| `RedactionChatClient` | Nothing: it rewrites what is sent, not what comes back | Nothing |
| `OpenTelemetryChatClient` | Keeps what the span of the attempt needs | Ends the span |
| `ModelMetadataChatClient` | Notes whether the update carries a finish reason | Raises the failure of a stream that was cut off (below) |
| `RateLimitingChatClient` | Adds up the usage | Replaces its reservation with the usage that was reported (section 8) |

| Rule | Detail |
|---|---|
| The first update | The first `ChatResponseUpdate` that reaches the consumer, whatever it holds. Before it, a failed attempt can be retried and a failed model can be replaced. After it neither happens: the consumer would see text twice |
| The last update | `ModelCallUsage` arrives on the last update of a stream ([01](01-solution-structure-and-contracts.md), section 4). The metering decorator cannot know that an update is the last without holding it back. It therefore adds an update of its own after the provider's last: no content, no role, the response id and no message id, and `ModelCallUsage` in `AdditionalProperties` under `GatewayKeys.Usage`. A consumer that assembles the updates into a `ChatResponse` gets no extra message, and `GetGatewayUsage()` works on the result. The update carries no message id because, in Microsoft.Extensions.AI 11.0.1, an update with a message id puts its `AdditionalProperties` on the message, where `GetGatewayUsage()` on the response would not find them (probe P3, `tests/Prism.Gateway.Probe/results/11.0.1/summary.txt`) |
| A stream that is cut off (GW-RES-7) | A complete stream ends with an update that carries a finish reason. A provider package raises `ModelResponseException` when its stream breaks after the first update ([03](03-providers-and-catalogue.md), section 1). `ModelMetadataChatClient` raises the same exception when a stream ends quietly with no finish reason, so that a package which misses the case cannot make a truncated answer look whole. The consumer has the updates that arrived, and then the exception from its enumerator. Nothing completes the response, nothing retries it, and no fallback is tried. The usage record has the outcome `failed` and the tokens that were reported |
| A consumer that stops reading | Disposing the enumerator, or cancelling, ends the provider's stream at once. The usage record has the outcome `cancelled` |
| Timeouts in a stream | `AttemptTimeout` bounds the wait for the first update, and after it each wait for the next. `TotalTimeout` ends with the first update. The deadline holds throughout (section 7) |
| A model that does not stream | A streamed call on a model that does not declare `Streaming` is refused before the provider is called ([03](03-providers-and-catalogue.md), section 6). The gateway does not turn a whole response into a stream, or a stream into a whole response |
| Delay | An update leaves the gateway within 1 ms of its arrival at the 95th percentile (GW-NFR-PERF-2). Between receiving an update and yielding it, no decorator awaits anything |

## 4. Parameters

Model parameters travel in `ChatOptions`, as `Microsoft.Extensions.AI` defines it. The gateway adds no options type for a call (GW-API-5).

| Parameter | Member of `ChatOptions` |
|---|---|
| Temperature | `Temperature` |
| Nucleus sampling | `TopP` |
| The output limit | `MaxOutputTokens` |
| Stop sequences | `StopSequences` |
| A seed | `Seed` |
| A reasoning effort | `Reasoning` |
| An option that one provider alone reads | `AdditionalProperties`, under a name that the provider package documents |

A default can be set for a connection and for a model.

```csharp
namespace Prism.Gateway;

public sealed record ModelParameters                     // a default; never the options of a call
{
    public float? Temperature { get; init; }
    public float? TopP { get; init; }
    public int? MaxOutputTokens { get; init; }
    public IReadOnlyList<string>? StopSequences { get; init; }
    public long? Seed { get; init; }
    public string? ReasoningEffort { get; init; }        // a value of the reasoning effort of ChatOptions, by name
    public IReadOnlyDictionary<string, JsonElement> Additional { get; init; } = new Dictionary<string, JsonElement>();
}
```

| Rule | Detail |
|---|---|
| Precedence | The caller's value, then the model's default (`Prism:Gateway:Catalogue:<connection>/<model>:Parameters`), then the connection's (`Prism:Gateway:Connections:<name>:Parameters`). A field that all three leave empty is not sent, and the provider's own default applies |
| Field by field | A value is taken whole. A caller's list of stop sequences replaces a default list. `AdditionalProperties` is merged name by name with `Additional`, and the caller's name wins |
| Where | `RetryChatClient`, once for a call, before the first attempt. It is the outermost decorator that is built for one connection and one model, and it is above the telemetry decorator, so the span of an attempt records the parameters that were sent |
| The caller's options are not changed | The merge is made on a copy (`ChatOptions.Clone`). Where there is nothing to merge, the caller's instance is passed on as it is |
| The model | The provider's client is made for one model. A caller's `ChatOptions.ModelId` that names another is removed from the copy: the model was chosen by the request |
| Everything else | Tools, the tool mode, the response format, instructions and a conversation id pass through unchanged |
| An output limit that a provider demands | Where no limit is set and the provider requires one, the provider package sends the descriptor's `MaxOutputTokens` |
| Not for a tenant | Defaults are the deployment's. A tenant's settings hold none in 1.0 |

## 5. Retry

### 5.1 The policy

```csharp
public sealed record ModelRetryPolicy
{
    public int MaxAttempts { get; init; } = 4;                                  // the first call and three retries
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(120);  // one attempt
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(180);    // every attempt on one model
}
```

| Rule | Detail |
|---|---|
| What is retried (GW-RES-1) | `ModelThrottledException`, `ModelTimeoutException` and `ModelUnavailableException` from the provider's client: a rate limit, a timeout, a server error or a failed connection. Nothing else: not a refused credential, an invalid request, a response that cannot be read, a missing capability, or a refusal by the gateway's own rate limiter |
| Delay | Exponential with full jitter. Before attempt *n* + 1 the delay is a random time between zero and the smaller of `MaxDelay` and `BaseDelay` × 2^(*n* − 1). The random source is injected, so that a test can fix it |
| Retry-after | A provider's value is used in place of the computed delay, and is not cut to `MaxDelay`: a retry that came sooner would be refused again. If it is longer than the time that is left, the call fails at once with the provider's exception, which still carries the value, instead of waiting to fail |
| Streams | A response is retried only before its first update (section 3) |
| Every call has a timeout (GW-RES-2) | `AttemptTimeout` for one attempt, and `TotalTimeout` for every attempt on one model with the delays between them. An attempt that runs out is cancelled and counts as a `ModelTimeoutException`, which is retried while time is left. An attempt never gets more than what remains of the total |
| A route | `TotalTimeout` is for one model. A route of three models can take three times as long. A caller that needs one bound for the whole call sets a deadline (section 7) |
| Waiting for a rate limit | The time an attempt waits for the gateway's own limiter counts against neither timeout (section 8). `RetryChatClient` creates the cancellation source of an attempt, and the limiter arms it through `ModelCallContext.StartAttemptClock` when it admits the attempt. In a pipeline with no limiter `RetryChatClient` arms it itself |
| Cancellation | The caller's cancellation is never retried and never turned into a timeout: it leaves the gateway as `OperationCanceledException`. A delay ends the moment the caller cancels |
| What a retry sends | The same messages and the same options. Redaction and the rate limiter run again, because they are beneath |
| One level only (GW-RES-6) | The gateway is the one place that retries a model call. A provider package switches its SDK's retries off ([03](03-providers-and-catalogue.md), section 1). A consumer reads `ModelException.Retryable`: a failure that says yes has already been retried here up to `MaxAttempts` times, and one that says no will fail again |
| Telemetry | `prism.gateway.model.retries` counts each retry and `prism.gateway.model.errors` each failed attempt ([07](07-hosting-observability-and-operations.md)) |

| Key | Meaning | Default |
|---|---|---|
| `Prism:Gateway:Retry:MaxAttempts` | From 1 to 10. 1 switches retry off | 4 |
| `Prism:Gateway:Retry:BaseDelay` | Greater than zero | 1 s |
| `Prism:Gateway:Retry:MaxDelay` | Not less than `BaseDelay` | 30 s |
| `Prism:Gateway:Retry:AttemptTimeout` | Greater than zero | 120 s |
| `Prism:Gateway:Retry:TotalTimeout` | Not less than `AttemptTimeout` | 180 s |
| `Prism:Gateway:Connections:<name>:Retry:*` | The same five for one connection. A value that is left out is the deployment's | none |

### 5.2 Why retry is a decorator

Prism-RAG retries in a resilience handler on each provider's `HttpClient`. Prism Gateway retries in a chat-client decorator, and the handler is not extracted. GW-PLT-9 asks for the reason.

| Reason | Detail |
|---|---|
| The core may not depend on an HTTP stack | GW-PLT-3. The handler comes with a resilience package |
| A third party's provider need not use `HttpClient` | It must get the same policy with no code of its own (GW-PRV-2) |
| A retry must see the call | Its deadline, its lane, and whether an update has been delivered. An HTTP handler sees a request and none of these (GW-API-8) |

The policy itself is the one Prism-RAG has: exponential backoff with jitter, retry-after, the same two timeouts, nothing after the first update. Prism-RAG's handler also holds a circuit breaker and a limit on concurrent requests. Neither moves with it: section 12 covers the first, and the second has no counterpart in 1.0.

## 6. Fallback

| Rule (GW-RES-3) | Detail |
|---|---|
| When | The model before has failed after its retries with a failure that may pass (`ModelThrottledException`, `ModelTimeoutException`, `ModelUnavailableException`), no update has been delivered, the deadline has not passed and the caller has not cancelled |
| When not | A refused credential, an invalid request, a response that cannot be read, a missing capability. Another model would hide a fault that someone has to fix |
| A refusal by the gateway's rate limiter | Counts as a failure that may pass: the next model may be on another connection, with buckets of its own |
| Order | The models of the route in their order, then `ModelRequest.Fallbacks` in theirs ([03](03-providers-and-catalogue.md), section 7) |
| What the next model is sent | The same messages, and the caller's options with the defaults of that model (section 4). It gets a `TotalTimeout` of its own. The gateway does not rewrite history for it: content that only the first provider can read is the consumer's to leave out |
| What is recorded | One usage record for each model that was tried. An abandoned model has the outcome `failed_over`: its metering decorator asks the fallback decorator whether another model follows. `ModelCallUsage.Model` names the model that answered, and `FailedOver` the models before it. `prism.gateway.model.fallbacks` counts each step |
| When every model fails | The failure of the last model is thrown. The failures before it are in their usage records and on the span of the call |
| Quota | Checked once, above. A call that was admitted may try every model of its route |
| Embeddings and reranking (GW-RES-4) | Never fall back: the vectors of two models cannot be compared, and neither can their scores (sections 9 and 10) |

`FallbackChatClient` starts from Prism-RAG's failover client, over a route in place of a workspace's model group. The failover client of `Microsoft.Extensions.AI` is not used: it is marked experimental ([01](01-solution-structure-and-contracts.md), section 9).

## 7. The deadline

`ModelRequest.Deadline` is an instant. No retry, no wait for a rate limit and no fallback goes beyond it (GW-API-8). It is compared with the host's `TimeProvider`.

| Decorator | How it honours the deadline |
|---|---|
| `QuotaChatClient` | A call that starts after the deadline fails at once. Nothing beneath is entered |
| `FallbackChatClient` | Tries no further model once it has passed, and throws the failure of the model it tried last |
| `UsageMeteringChatClient` | Puts it in the context of the call. Records the call however it ends |
| `RetryChatClient` | Works to the earlier of the deadline and the end of `TotalTimeout`. An attempt gets no more time than is left. A delay that would end after the deadline is not started |
| `RateLimitingChatClient` | Does not start a wait that would end after it (section 8) |
| The provider's client | Knows nothing of it. It sees a cancellation |

| Case | What the consumer gets |
|---|---|
| The deadline passes during an attempt | The attempt is cancelled. `ModelTimeoutException`, code `model.timeout` |
| The deadline has passed before the call starts | The same, and no provider is called |
| A delay or a wait does not fit in the time that is left | The failure that caused it, at once: the provider's `ModelThrottledException` with its retry-after, or the limiter's with its wait |
| The deadline passes in the middle of a stream | The stream ends with `ModelTimeoutException`. The updates that were delivered stay delivered |
| The caller cancels | `OperationCanceledException`. A deadline is never reported as a cancellation, nor a cancellation as a timeout |
| No deadline was given | `TotalTimeout` bounds the attempts on each model. A background call can wait for a rate limit until it is admitted or cancelled |

Prism-Agents passes the remaining time of a run as the deadline, so that a retry cannot outlive the run that asked for it.

## 8. Rate limiting and lanes

Rate limiting is off until a limit is set for a connection (GW-RES-5). A request names a lane, interactive or background, in `ModelUse.Lane`. The default is interactive (GW-API-3).

| Aspect | Design |
|---|---|
| What is limited | Requests a minute and tokens a minute, for one tenant on one connection. Either can be left unset |
| The bucket | One `TokenBucket` for each limit. Its capacity is the limit of one minute. It refills continuously, at a sixtieth of the limit each second, and starts full |
| The key | Tenant, then connection, in `RateLimiterRegistry`. A bucket is never shared between tenants (GW-TEN-3). The models of one connection share its buckets, as they share the provider's own limit |
| Reserve | Before an attempt the decorator takes one request, and an estimate of the tokens: the prompt as the approximate token counter counts it ([03](03-providers-and-catalogue.md), section 8), and the call's `MaxOutputTokens`, or `OutputEstimate` where the call sets none. An exact tokenizer is not used here: the estimate is replaced by the reported usage, and an exact count of a long prompt would cost more than section 13 allows |
| Reconcile | When the response ends, the estimate is replaced by the input and output tokens that the provider reported. A response with no usage keeps the estimate. An attempt that fails keeps its request and gives its tokens back |
| Debt | A balance can fall below zero after a reconciliation. Later calls wait until it is positive again. A call whose estimate is larger than the bucket is admitted when the bucket is full |
| Order of waiting calls | Interactive calls before background calls, and first come, first served within a lane. A bulk job therefore cannot starve a user's call on the same connection |
| Interactive lane | A call that would wait longer than `InteractiveMaxWait` is refused at once with `ModelThrottledException`, whose `RetryAfter` is the wait that was computed. It takes no reservation |
| Background lane | The call waits until it is admitted. If the wait that was computed would end after the deadline, it is refused at once in the same way |
| A refusal is not retried | The limiter sets `RefusedByRateLimit` on the context of the call, and `RetryChatClient` does not retry such a failure: a retry would turn a fast refusal into a wait |
| The wait and the timeouts | A wait counts against neither `AttemptTimeout` nor `TotalTimeout`: the clock of an attempt starts when the limiter admits it, and the waits are added to the total. Only the deadline and the caller's cancellation bound a wait |
| Scope | Each process keeps its own buckets. With *n* instances a tenant can reach *n* times a limit, and an operator divides the provider's limit by the number of instances. GW-NFR-SCL-1 allows this, and open question 5 of the requirements asks whether 1.0 needs more |
| Telemetry | `prism.gateway.ratelimit.waits` for a call that waited, and `prism.gateway.ratelimit.refusals` for one that was refused |

| Key under `Prism:Gateway:RateLimits` | Meaning | Default |
|---|---|---|
| `Connections:<connection>:RequestsPerMinute` | For each tenant on the connection | unset: no limit |
| `Connections:<connection>:TokensPerMinute` | As above | unset: no limit |
| `InteractiveMaxWait` | The longest wait of a call in the interactive lane | 2 s |
| `OutputEstimate` | The tokens reserved for the output of a call that sets no output limit | 1,024 |

A tenant's settings can lower either limit for that tenant, and cannot raise one ([06](06-tenancy-and-security.md)). A change of a limit moves the rate and the capacity of the bucket and keeps its balance.

## 9. The embedding pipeline

![The embedding pipeline: quota, usage metering, retry, telemetry, model metadata, rate limiting, batching, and the provider's generator](images/embedding-pipeline.svg)

*Figure 2. The embedding pipeline.*

| # | Decorator | Does | Made |
|---|---|---|---|
| 1 | `QuotaEmbeddingGenerator` | As for chat | per request |
| 2 | `UsageMeteringEmbeddingGenerator` | One usage record for a call, with the sum of the usage of its batches. Attaches `ModelCallUsage` to the result | per request |
| 3 | `RetryEmbeddingGenerator` | The policy of section 5 | cached |
| 4 | `OpenTelemetryEmbeddingGenerator` | The one of `Microsoft.Extensions.AI`: a span for each attempt, over all of its batches | cached |
| 5 | `ModelMetadataEmbeddingGenerator` | As for chat | cached |
| 6 | `RateLimitingEmbeddingGenerator` | Reserves for the whole call: one request for each batch, and the tokens of every input | cached |
| 7 | `BatchingEmbeddingGenerator` | Splits the inputs of one call into requests that the provider accepts (GW-PRV-9) | cached |
| 8 | The provider's generator | Under the package's error mapping | cached |

| Difference from chat | Reason |
|---|---|
| No fallback (GW-RES-4) | The vectors of two models cannot be compared. A route for embeddings has exactly one model, and a request with `Fallbacks` is refused ([03](03-providers-and-catalogue.md), section 7) |
| No redaction | A consumer stores the text it embeds beside the vector, and a vector made from other text would not match what is stored. A consumer that must mask text does so before it stores and embeds it |
| No streaming | The interface has none |
| Options | `EmbeddingGenerationOptions` pass through. A width that the model does not offer is refused by the provider as an invalid request |

**Batching.**

| Rule | Detail |
|---|---|
| Limits | A request to the provider holds at most `MaxInputs` inputs and at most `MaxTokens` tokens, as the model's token counter counts them ([03](03-providers-and-catalogue.md), section 8) |
| The plan | Inputs are taken in order. A batch is closed when the next input would pass either limit. An input that alone passes the token limit goes in a batch of its own. The plan is made once for a call, by the rate limiter, which needs the number of batches, and is kept on the context of the call |
| Order | The result holds one vector for each input, in the order of the inputs, whatever order the batches returned in |
| Concurrency | At most `Concurrency` batches of one call are in flight |
| A batch fails | The batches in flight are cancelled, and the call fails with the failure of that batch. No partial result is returned: the interface has no place for one |
| A retry | `RetryEmbeddingGenerator` sends the call again when the failure may pass. The vectors of the batches that had succeeded are kept on the context of the call, and only the other batches are sent again |
| Usage for each batch | Every batch reports its own usage. The batching decorator adds each to the context of the call as it arrives, so a call that fails after three good batches still records their tokens. A result carries the sum |
| No inputs | A call with no input is refused with `ModelRequestException` before a provider is called |
| An input that is too long | The gateway does not shorten an input. The provider refuses it as an invalid request |
| A call larger than a limit | The limiter admits it when the bucket is full and lets the balance fall below zero (section 8). A consumer that embeds in bulk keeps one call beneath its tokens-a-minute limit, and uses the background lane |

| Key under `Prism:Gateway:Connections:<name>:EmbeddingBatch` | Meaning | Default |
|---|---|---|
| `MaxInputs` | Inputs in one request to the provider | 128 |
| `MaxTokens` | Tokens in one request to the provider | 100,000 |
| `Concurrency` | Batches of one call in flight | 4 |

## 10. Reranking

`Microsoft.Extensions.AI` has no interface for reranking, so the gateway defines one. GW-PLT-2 is kept: nothing stands in for an abstraction that exists.

```csharp
namespace Prism.Gateway;

public interface IReranker
{
    ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct);
}

public sealed record RerankResponse
{
    public required IReadOnlyList<RerankResult> Results { get; init; }   // best first; at most topN of them
    public string? ModelId { get; init; }
    public UsageDetails? Usage { get; init; }                            // as the provider reported it
    public ModelCallUsage? GatewayUsage { get; init; }                   // set by the gateway; null from a provider
}

public readonly record struct RerankResult(int Index, double Score);     // Index: the document's position in the request
```

| Aspect | Design |
|---|---|
| The pipeline | `QuotaReranker` → `UsageMeteringReranker` → `RetryReranker` → `RateLimitingReranker` → the provider's `IReranker`. The first two are made for each request. The others are cached under the key of section 2, with the kind `Rerank` |
| Results | Ordered by score, best first. `Index` refers to the list of the request. A `topN` of null returns every document. A score is the provider's, and is comparable only within one response |
| No fallback | As for embeddings: a route for reranking has exactly one model |
| The rate limit | One request, and as tokens the documents and the query once for each document |
| Usage (GW-PRV-11) | Recorded as for other models: one usage record for a call, with the kind `Rerank` and what the provider reported ([04](04-usage-cost-and-quotas.md)) |
| Telemetry | `Microsoft.Extensions.AI` has no instrumentation for reranking, so this pipeline has no telemetry decorator. [07](07-hosting-observability-and-operations.md) says what a reranking call emits |
| Providers | None of the three provider packages of 1.0 offers a reranking model. A package that does implements `IRerankModelProvider` ([03](03-providers-and-catalogue.md), section 1) and passes `TCK-MODEL-RERANK`. The testing package has `ScriptedReranker` |
| Status | A Should, and open question 2 of the requirements |

## 11. What a consumer's decorators can rely on

A consumer wraps the client that the gateway returned with decorators of its own, in the usual way of `Microsoft.Extensions.AI` (GW-API-7). Prism-Agents puts four above it: the function-invoking client, its step journal, its context strategy and the budget of a run. Each line below is part of the contract, and a change to one is a breaking change (GW-EXT-2).

| # | A decorator above the gateway can rely on this |
|---|---|
| 1 | The client is an ordinary `IChatClient`. It serves many calls, and concurrent calls. Disposing it does nothing |
| 2 | One call on the client is one call for the gateway: one quota check, one span `prism.gateway.call`, and one usage record for each model that was tried. A decorator above sees one call where the gateway may have made several attempts |
| 3 | The caller's messages and options are never changed. Where the gateway alters what is sent, it alters a copy |
| 4 | No tool is invoked. Tool declarations go to the provider unchanged, and the model's tool calls come back as content |
| 5 | A response carries `ModelCallUsage` under `GatewayKeys.Usage`. In a stream it is on the last update, which the gateway adds and which holds nothing else |
| 6 | A failure is one of the exceptions of [01](01-solution-structure-and-contracts.md), section 7, each of which is a `ModelException` with a stable code. The one other exception is `OperationCanceledException`, and only when the caller's own token was cancelled. An exception that a provider package let through is wrapped in `ModelResponseException` |
| 7 | `Retryable` tells the truth. True: the gateway has already retried, and a later call can succeed. False: the same call will fail again |
| 8 | Streamed updates arrive as the provider sent them: none is held back, merged, reordered or repeated. The first update is never repeated, because nothing is retried or replaced after it |
| 9 | A stream that ends without an exception is complete: it carried a finish reason |
| 10 | Cancellation is honoured promptly. A delay or a wait ends at once, and a provider call ends as soon as the SDK observes the token. A consumer that stops reading a stream stops the provider's stream |
| 11 | `ChatResponse.ModelId` is the provider's name for the model that answered. `ModelCallUsage.Model` is its reference, and `FailedOver` lists what was tried before it |
| 12 | `GetService` answers for `ChatClientMetadata`, with the provider and the first model of the route, and for `ResolvedRoute` |
| 13 | A call that a consumer answers itself, from a journal or a cache, never reaches the client and costs nothing here: no quota, no record, no reservation |

| A consumer's decorator must | Reason |
|---|---|
| Pass the cancellation token on | The consumer's cancellation travels on it |
| Forward a streamed update before it does anything else with it | Or the guarantee of GW-API-6 ends at the gateway |
| Not retry at once a failure that the gateway has already retried | GW-RES-6. A later retry, by a durable host for example, is a new call |
| Ask for a new client when its tags or its deadline change | They are fixed in the request |
| Not depend on `RawRepresentation` | It is the SDK's object. It differs from provider to provider, and so after a fallback |

## 12. Optional behaviours

Both are Could, and neither is in 1.0.

| Behaviour | What it would do | What 1.0 does |
|---|---|---|
| Prompt caching (GW-RES-8) | Where a model declares `PromptCaching`, a decorator beneath retry would keep the stable prefix of a request stable, and have the provider package mark it as cacheable in the way its API asks | Cached-input and cache-write tokens are reported and priced where a provider reports them ([04](04-usage-cost-and-quotas.md)). The gateway never reorders messages or tools, so a provider that caches by itself finds the prefix that a consumer kept stable. A consumer can mark a prefix through a provider's own option in `AdditionalProperties` |
| Resting a failing connection (GW-RES-9) | A breaker for one tenant on one connection, beneath retry. When the share of failed attempts in a window passes a threshold, calls fail at once with `ModelUnavailableException` and a `RetryAfter` for the rest of the pause, so that a route moves to its next model without waiting | A failing connection costs each call its retries, within `TotalTimeout` and the deadline. Prism-RAG's breaker is part of its HTTP handler and does not move (section 5.2) |

## 13. A time budget for the pipeline

GW-NFR-PERF-1 allows the gateway 2 ms for a chat call at the 95th percentile, with the in-memory stores and without the provider's time. Overhead is the duration of a call less the time inside the provider's client, and less the delays that the gateway takes on purpose: a backoff, a wait for a rate limit. `prism.gateway.call.overhead` reports it in production as the benchmark measures it.

| Part of a call | Budget at the 95th percentile |
|---|---|
| Resolve the request and make decorators 1 to 3, for a consumer that asks for a client for each call | 0.20 ms |
| The quota check, from cached counters | 0.05 ms |
| Take the pipeline from the cache, check the call's capabilities, merge the parameters | 0.10 ms |
| The telemetry decorator: a span, its attributes, two histograms | 0.25 ms |
| The rate limiter: count the prompt, reserve, reconcile | 0.40 ms |
| The usage record: build it, price it, hand it to the recorder; `ModelCallUsage` | 0.15 ms |
| Everything else: nine calls down and back, allocation, scheduling | 0.85 ms |
| **Total** | **2.00 ms** |

The budget is for a pipeline with rate limiting on and redaction off: the time of a redactor is the host's.

| Requirement | Target | How the pipeline meets it |
|---|---|---|
| GW-NFR-PERF-1 | Overhead of a chat call at most 2 ms at the 95th percentile | The budget above |
| GW-NFR-PERF-2 | A streamed update leaves within 1 ms of its arrival | No decorator awaits anything between receiving an update and yielding it. The work for one update is a few field reads and one pass over its contents (section 3) |
| GW-NFR-PERF-3 | 1,000 concurrent calls that wait on providers, with no thread for each | Every decorator is asynchronous from end to end. A waiting call holds its state machines, one context and at most two timers. The transport puts no limit on connections to one endpoint ([03](03-providers-and-catalogue.md), section 4) |

| Tactic | Detail |
|---|---|
| Nothing is built for a call that can be built for a key | Decorators 4 to 9, the provider's client, the token counter and the merged defaults |
| No I/O | A call with warm caches reaches no store, no secret provider and no settings store. Handing a record to the recorder is a write to a channel ([04](04-usage-cost-and-quotas.md)) |
| No lock across an await | Buckets and caches change under short locks or interlocked operations. A waiting call is a queued continuation and a timer |
| Keyed by tenant | Buckets, cached pipelines and quota counters are a tenant's own, so a tenant at its limits does not queue another tenant's calls (GW-NFR-SCL-2) |
| Timers from `TimeProvider` | Every delay and timeout, so that a test of them does not wait |

[10](10-test-strategy-and-conformance.md) defines the benchmarks and the machine they run on.

## 14. What the pipeline relies on

The design rests on these behaviours of `Microsoft.Extensions.AI` and of .NET. The probe of GW-PLT-11 pins each ([10](10-test-strategy-and-conformance.md), section 6).

| # | Behaviour | Used in |
|---|---|---|
| P1 | `OpenTelemetryChatClient` and `OpenTelemetryEmbeddingGenerator` take a source name, and a switch for content that is set in code | Sections 1 and 9 |
| P2 | The telemetry decorator reads the provider and the model from the `ChatClientMetadata` of the client beneath it, and its span is the current activity while that client runs | Decorator 7 |
| P3 | Assembling updates into a `ChatResponse` merges their `AdditionalProperties`, and an update with no role and no content adds no message | Section 3, the last update |
| P4 | A streamed response reports its usage as `UsageContent` | Sections 3 and 8 |
| P5 | `ChatOptions.Clone` copies every member, `Reasoning` and `AdditionalProperties` included | Section 4 |
| P6 | A value put in an `AsyncLocal` before a call of `MoveNextAsync` is visible to the iterators beneath it for that step | Section 2, the context of a call |
