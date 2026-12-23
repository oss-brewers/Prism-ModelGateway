# 03 — Providers and Catalogue

> **Revised 2026-12-23:** section 1, where the error-mapping helpers live and where a broken stream is detected; section 9, what the Anthropic SDK can send ([implementation/STATUS.md](../implementation/STATUS.md), section 4). Also: section 9, `AddOpenAICompatible(name)` registers the connection, and a configured connection that names no provider takes the provider of a registration of the same name.

This document specifies how a provider plugs into Prism Gateway, what a connection is and where it comes from, how a request becomes a client, how credentials and provider clients are held, what the catalogue knows about a model, how routes and defaults are resolved, how tokens are counted, the three provider packages of version 1.0, how a provider's failures become the gateway's errors, and the check of a connection. It satisfies sections 7.2 and 7.3 of the [requirements](../requirements/system-requirements.md), and GW-API-1, GW-API-10, GW-API-11, GW-SEC-2 and GW-SEC-4.

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations.

The contracts a consumer sees (`IModelGateway`, `ModelRequest`, `IModelCatalogue`, `ModelDescriptor`) are in [01](01-solution-structure-and-contracts.md), section 4. The pipeline that is built around a provider's client is in [02](02-call-pipeline.md). Tenant settings, secrets and the endpoint guard are in [06](06-tenancy-and-security.md).

## 1. The provider interface

A provider is a package that can make a client for a model on a connection. It is defined by public interfaces, so that a third party can add one without changing the core (GW-PRV-2, GW-EXT-1).

```csharp
namespace Prism.Gateway.Providers;

public interface IModelProvider
{
    string Id { get; }                                                  // "anthropic", "openai", "ollama"; lower case, stable
    IReadOnlySet<ModelKind> Kinds { get; }                              // the kinds of model it can serve
    ConnectionSchema Schema { get; }                                    // the settings a connection of this provider accepts
    IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection);          // the table that ships with the package
    ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct);   // the provider's own description, or null
    ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct);         // GW-CAT-5
    ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct);                    // GW-PRV-8
}

public interface IChatModelProvider : IModelProvider
{
    IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model);
}

public interface IEmbeddingModelProvider : IModelProvider
{
    IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model);
}

public interface IRerankModelProvider : IModelProvider
{
    IReranker CreateReranker(ConnectionContext connection, ModelDescriptor model);
}

public sealed record ConnectionContext
{
    public required string Tenant { get; init; }
    public required string Name { get; init; }                          // the connection's name
    public required Uri Endpoint { get; init; }                         // the provider's default where the connection names none
    public required IReadOnlyDictionary<string, string> Settings { get; init; }
    public SecretValue? Credential { get; init; }                       // null for a provider that needs none, such as a local Ollama
    public required HttpMessageHandler Transport { get; init; }         // the gateway's shared handler for the endpoint (section 4)
    public required TimeProvider Time { get; init; }
}

public sealed record ConnectionSchema(IReadOnlyList<ConnectionSetting> Settings, bool CredentialRequired, Uri? DefaultEndpoint);
public sealed record ConnectionSetting(string Name, string Description, bool Required, string? Default);
```

A provider is registered with `AddModelProvider<T>()`, or with the builder method of its package (`AddAnthropic`, `AddOpenAI`, `AddOpenAICompatible(name)`, `AddOllama`). A builder method also registers a default connection under its name (`AddDefaultConnection`). A connection in configuration that names no `Provider` takes the provider of a connection that a builder method registered under the same name, and otherwise the provider whose identifier is the connection's name. Only `ModelClientCache` calls a `Create…` method (rule 8 of [01](01-solution-structure-and-contracts.md), section 3).

**What every provider package must do.** The conformance suites check each row ([10](10-test-strategy-and-conformance.md), section 7).

| Obligation | Detail |
|---|---|
| Return the framework's client | `CreateChatClient` returns an `IChatClient`, and `CreateEmbeddingGenerator` an `IEmbeddingGenerator<string, Embedding<float>>`. No interface of the gateway stands in for them (GW-PLT-2) |
| Wrap it in an error-mapping decorator | The outermost object a provider returns is its own decorator, which turns every failure into one of the first seven exceptions of the error model (section 10). No exception of an SDK escapes (GW-PRV-6) |
| Switch the SDK's retries off | The SDK's retry count is set to zero, and its own timeout is set to infinite. The gateway's `RetryChatClient` is the one place that retries and that times an attempt out (GW-PRV-7, GW-RES-6) |
| Use the transport it is given | Every HTTP request goes through `ConnectionContext.Transport`. A provider creates no handler and no socket of its own |
| Hold no state of a call | A client is shared by every call of one tenant on one connection and one model. It is safe for concurrent use |
| Report usage in one form | `InputTokens` holds every input token, with the cache counts as parts of it. `OutputTokens` holds every output token, with reasoning as a part of it ([04](04-usage-cost-and-quotas.md), section 3). In a stream the usage arrives as `UsageContent` |
| Report a broken stream | A stream that ends without a finish reason after its first update raises `ModelResponseException` (GW-RES-7). `ErrorMappingChatClientBase` does this for every package that derives it, because an SDK can complete a truncated stream silently (the OpenAI SDK does). `ProviderErrorMap`, `ErrorMappingChatClientBase` and `FailedResponseObserver` (for SDKs that hide the response's headers) are in the abstractions, namespace `Prism.Gateway.Providers`, since a provider package may reference only the abstractions and its SDK |
| Honour cancellation | A cancelled token ends the request and releases the connection. The `OperationCanceledException` passes through and is not mapped |
| Name itself | `ChatClientMetadata` carries the provider's identifier, the endpoint and the model |
| Keep the credential out of sight | The credential is revealed only where the request is signed. It appears in no exception message, log record or metadata (GW-SEC-1) |

## 2. Connections

A connection is a provider, an endpoint, settings and a reference to a credential, under a name. A model reference names a connection, not a vendor, so that one deployment can hold two connections to the same vendor with different credentials or endpoints (GW-PRV-3).

```csharp
namespace Prism.Gateway;

public sealed record ConnectionDefinition
{
    public required string Name { get; init; }                          // letters, digits and hyphens; lower case
    public required string Provider { get; init; }                      // an IModelProvider.Id
    public Uri? Endpoint { get; init; }                                 // null: the provider's default
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public SecretReference? Credential { get; init; }                   // a reference, never a value
    public bool AllowInsecureTransport { get; init; }                   // plain HTTP needs this, on this connection (GW-SEC-4)
    public ModelParameters? Parameters { get; init; }                   // defaults for every model of the connection
    public ModelRetryPolicy? Retry { get; init; }                       // null: the deployment's policy
    public ConnectionOrigin Origin { get; init; }
    public required string Version { get; init; }                       // changes whenever the definition changes
}

public enum ConnectionOrigin { Deployment, Tenant, Host }
```

**Where a connection comes from (GW-PRV-4, GW-PRV-5).** A name is looked up in this order, and the first source that has it wins.

| # | Source | What it holds | Changes apply |
|---|---|---|---|
| 1 | The tenant's settings: `TenantModelSettings.Connections` ([06](06-tenancy-and-security.md), section 2) | A connection of the tenant's own, or an overlay: an entry with no provider gives the deployment's connection of that name the tenant's credential | To calls that start after the change (GW-TEN-7) |
| 2 | The host's `IConnectionSource`, where one is registered | What the host keeps in its own store. Prism-RAG's provider instances of a workspace are the first such source | When the source reports a new version |
| 3 | The deployment's configuration: `Prism:Gateway:Connections:<name>` | The operator's connections, usable by every tenant that is permitted them | At start-up |

A tenant can therefore use a deployment's connection with a credential of its own, without repeating the endpoint or the settings. A tenant's own endpoint is used only when `Prism:Gateway:Tenancy:AllowTenantConnections` is true and the endpoint passes the endpoint guard ([06](06-tenancy-and-security.md), section 7).

```csharp
namespace Prism.Gateway.Hosting;

public interface IConnectionSource
{
    ValueTask<ConnectionDefinition?> FindConnectionAsync(string tenant, string name, CancellationToken ct);
    ValueTask<IReadOnlyList<ConnectionDefinition>> ListConnectionsAsync(string tenant, CancellationToken ct);
    ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct);
    ValueTask<IReadOnlyList<ModelRef>?> FindRouteAsync(string tenant, string name, CancellationToken ct);
    ValueTask<ModelRef?> FindDefaultAsync(string tenant, ModelKind kind, CancellationToken ct);
}
```

The default source is the deployment's configuration and the gateway's own tenant settings, in the order of the table. A host's source is consulted between them. Its answers are cached for at most `Prism:Gateway:Tenancy:SettingsCacheExpiry`, and a connection's `Version` is part of the key of every client built from it, so a changed connection is never served by an old client.

**A connection in configuration.**

| Key under `Prism:Gateway:Connections:<name>` | Meaning | Default |
|---|---|---|
| `Provider` | The provider's identifier | The connection's name, where a provider of that name is registered |
| `Endpoint` | The base address | The provider's default |
| `Credential` | The name of a secret | `Prism:Gateway:Secrets:<name>` in the default secret provider |
| `AllowInsecureTransport` | Permits an `http` endpoint | false |
| `Settings:*` | Settings of the provider's `ConnectionSchema` | The schema's defaults |
| `Parameters` | `ModelParameters` for every model of the connection ([02](02-call-pipeline.md), section 4) | none |
| `Retry:*` | A `ModelRetryPolicy` for this connection ([02](02-call-pipeline.md), section 5) | The deployment's |
| `EmbeddingBatch` | Limits of one embedding request ([02](02-call-pipeline.md), section 9) | 128 inputs, 100,000 tokens |

A connection is validated when the host starts, or when a tenant's settings are written: the provider is registered, the settings fit its schema, a credential is named where the schema requires one, and the endpoint uses `https` unless the connection allows otherwise (GW-EXT-5, GW-SEC-4).

## 3. From a request to a client

One service resolves a model reference, a route or a default to a ready client (GW-API-1).

![From a request to a client: the target is resolved to a route, each model to a connection and a descriptor, the tenant's policy is checked, the credential is fetched, and the cached pipeline is found or built](images/resolution.svg)

*Figure 1. From a request to a client.*

| # | Step | Detail | Refused with |
|---|---|---|---|
| 1 | The tenant | `ModelRequest.Tenant` must not be empty. The tenant's settings are read through a cache ([06](06-tenancy-and-security.md), section 2). Settings that cannot be read refuse the request (GW-SEC-9) | `ArgumentException`; `gateway.unavailable` |
| 2 | The target becomes a route | A model is a route of one. A route name or a default is resolved as section 7 says. `ModelRequest.Fallbacks` are appended | `route.unknown`, `model.unknown` |
| 3 | Each model: its connection and its descriptor | The connection by the order of section 2. The descriptor by the order of section 5 | `connection.unknown`, `model.unknown` |
| 4 | The tenant's policy | Each model must be among the tenant's permitted connections and models. Then the kind must be the kind that was asked for, and each model must declare what `ModelRequest.Requires` names (section 6) | `model.not_permitted`, `model.capability_missing` |
| 5 | The cached parts | For each model, `ModelClientCache` finds or builds the provider's client and decorators 4 to 9 (section 4). Building fetches the credential and checks a tenant's endpoint | `endpoint.blocked`, `gateway.unavailable` |
| 6 | The request's own decorators | Quota, fallback where the route has more than one model, and usage metering are made around the cached parts ([02](02-call-pipeline.md), section 2) | — |

| Rule | Detail |
|---|---|
| Refused at once | Each refusal is an exception from `GetChatClientAsync`, before any provider is called. Nothing is recorded in the ledger, because no provider was reached |
| Cheap (GW-API-4) | In the usual case every step is a lookup in memory: the tenant's settings, the resolved route and the cached pipeline. The budget is in [02](02-call-pipeline.md), section 13 |
| The same for every kind | `GetEmbeddingGeneratorAsync` and `GetRerankerAsync` follow the same steps, with the pipeline of their kind |
| A fallback is checked as strictly as the target | A fallback that the tenant may not use, or that is unknown, refuses the request. It is not dropped in silence, because a route that is shorter than it was configured is a fault to be seen |

## 4. Credentials and the client cache

A provider's client is expensive to make and holds a credential. The gateway makes it once and keeps it. A consumer never caches a client (GW-API-4).

```csharp
namespace Prism.Gateway.Pipeline;                        // internal to the package PrismAI.Gateway

internal readonly record struct ModelClientKey(
    string Tenant, ModelKind Kind, string Connection, string ConnectionVersion, string Model,
    string? CredentialVersion, bool CaptureContent, int SettingsVersion);
```

| Topic | Design |
|---|---|
| The key | The tenant is always part of it. Two tenants never share a provider's client, a cache entry or a rate-limit bucket, even on the same deployment connection with the same credential (GW-TEN-3) |
| What an entry holds | The provider's client and decorators 4 to 9 of [02](02-call-pipeline.md), section 1, with the policy of the connection and the model: retry, parameters, rate limits, redaction and the content-capture choice |
| Building | One build for a key at a time. Calls that arrive meanwhile wait for the same build. A build that fails is not cached |
| When the credential is fetched (GW-SEC-2) | When an entry is built, through `ISecretProvider`, for the tenant. Never at start-up and never for a connection that is not used |
| How long it is kept | An entry lives until its credential is `Prism:Gateway:Secrets:MaxAge` old (5 minutes by default, a proposal). The next request builds a new entry and fetches the credential again, so a rotated credential takes effect within that time with no restart. Where the secret provider reports a version, an unchanged version keeps the provider's client and renews only the age |
| A refused credential | A `ModelAuthenticationException` removes the entry at once. The call that met it is not retried, because the error says a retry cannot succeed. The next request fetches the credential again |
| A change of settings | The tenant's settings version and the connection's version are in the key. Entries of older versions are removed when the change is seen |
| Idle entries | An entry that was not used for `Prism:Gateway:Tenancy:ClientIdleExpiry` (30 minutes) is removed and disposed. At most `Prism:Gateway:Tenancy:MaxCachedClients` (10,000) entries are held, and the one used longest ago goes first |
| Disposal | An entry that is removed is disposed once the calls that hold it have ended. A streamed response in flight keeps its client |
| Telemetry | `prism.gateway.clients.cached` reports the number of entries |

**The transport.** The gateway owns one `SocketsHttpHandler` for each endpoint in the process. It holds pooled connections and no credential, so it is shared across tenants and outlives every cache entry.

| Setting of the handler | Value |
|---|---|
| Connections to one endpoint | No limit. A waiting call holds a connection or a stream of one, and the limit on concurrency is the rate limit, not the pool |
| Pooled connection lifetime | 5 minutes, so that a change in name resolution is followed |
| Connect timeout | 10 seconds |
| TLS | Required. Plain HTTP only where the connection sets `AllowInsecureTransport` (GW-SEC-4). The platform's certificate validation is never switched off |
| Proxy | The system's settings, unless `Prism:Gateway:Connections:<name>:Settings:Proxy` names one |
| A tenant's endpoint | The handler of an endpoint that came from a tenant's settings checks each address it connects to through the endpoint guard ([06](06-tenancy-and-security.md), section 7) |

## 5. The catalogue

The catalogue answers what a model is and what it can do. Each model has a descriptor: its kind, its capabilities, its context window, its output limit, the dimensions of its embeddings and its tokenizer (GW-CAT-1). The record is `ModelDescriptor`, in [01](01-solution-structure-and-contracts.md), section 4.

**Where a descriptor comes from (GW-CAT-2).** The sources are merged field by field, and a higher row wins.

| # | Source | Used for |
|---|---|---|
| 1 | The operator's configuration: `Prism:Gateway:Catalogue:<connection>/<model>` | A correction, or a model that no table knows: a fine-tuned model, a model behind a compatible endpoint |
| 2 | The host's `IConnectionSource.ListModelsAsync` | Models that the host keeps, such as those of a Prism-RAG workspace |
| 3 | The provider's own description: `IModelProvider.DescribeAsync` | A provider that can describe a model, as an Ollama server can. Cached for 10 minutes for each connection and model |
| 4 | The table that ships with the provider package: `DescribeKnownModels` | The vendor's published models, by exact name and by the name without its date suffix |

A model that no source describes is unknown, and is refused with `model.unknown`. The gateway does not guess what a model can do: a guess that is wrong fails at the provider, later and less clearly.

| Key under `Prism:Gateway:Catalogue:<connection>/<model>` | Meaning |
|---|---|
| `Kind` | `Chat`, `Embedding` or `Rerank` |
| `Capabilities` | A list of the names of `ModelCapabilities` |
| `ContextWindow`, `MaxOutputTokens` | In tokens |
| `EmbeddingDimensions` | For an embedding model |
| `TokenizerId` | The tokenizer that section 8 looks up |
| `Parameters` | `ModelParameters` for this model, which win over the connection's ([02](02-call-pipeline.md), section 4) |

The catalogue's corrections are read through `IOptionsMonitor`, and take effect without a restart.

| Operation of `IModelCatalogue` | Behaviour |
|---|---|
| `DescribeAsync(tenant, model)` | The merged descriptor. A consumer asks before it uses a model, so that it can reject a configuration when that configuration is built (GW-CAT-3). Prism-Agents asks when an agent is built |
| `ListModelsAsync(tenant, connection)` | The models of a connection that the tenant may use: those of the sources above, and those that the provider lists and a source describes (GW-CAT-5) |
| `ResolveAsync(tenant, target, fallbacks)` | Steps 2 to 4 of section 3, without building a client. It throws what a request for a client would throw |
| `GetTokenCounter(model)` | Section 8 |
| `EstimateCost(model, inputTokens, outputTokens)` | The cost at the price table in effect, or null when the model has no price ([04](04-usage-cost-and-quotas.md), section 4) |

Every operation takes the tenant. A tenant sees only the connections and models it is permitted, and an unknown model and one that is not permitted to the tenant cannot be told apart by listing.

## 6. Capability checks

A request that needs a capability which the model does not declare is refused before a provider is called (GW-CAT-4). There are two moments.

| Moment | What is checked | Where |
|---|---|---|
| When a client is asked for | `ModelRequest.Requires` against each model of the resolved route | Step 4 of section 3 |
| When a call is made | What this call needs, read from its messages and options, against the model about to be called | `UsageMeteringChatClient`, before the call enters the pipeline of a model ([02](02-call-pipeline.md), section 2) |

| The call has | It needs |
|---|---|
| A streamed call (`GetStreamingResponseAsync`) | `Streaming` |
| `ChatOptions.Tools` with at least one function | `Tools` |
| `ChatOptions.AllowMultipleToolCalls` set to true | `ParallelToolCalls` |
| `ChatOptions.ResponseFormat` with a JSON schema | `StructuredOutput` |
| A message with image content | `ImageInput` |
| A message with other data content | `FileInput` |
| A cache hint that the caller set | `PromptCaching` |

| Rule | Detail |
|---|---|
| The refusal | `ModelCapabilityException`, code `model.capability_missing`. It names the model and the capability. No usage record is made, because no provider was reached |
| Reasoning | A reasoning effort on a model that does not declare `Reasoning` is not a refusal: the parameter is dropped, as [02](02-call-pipeline.md), section 4 specifies for parameters a model does not read |
| With fallbacks | A fallback model that lacks what the call needs is skipped, and the skip is counted as a fallback that did not answer. When no model of the route can serve the call, the refusal names the first |
| No emulation | The gateway does not turn a whole response into a stream, or tool calls into prompt text. A capability is the model's or it is absent |
| Embeddings | A request for vectors of a size the model does not produce is refused: `EmbeddingGenerationOptions.Dimensions` must equal `EmbeddingDimensions`, unless the descriptor lists the sizes the model can shorten to |

## 7. Routes and defaults

A route is a named, ordered list of model references. The first is used, and the others are fallbacks (GW-API-10). A default names the model of a kind (GW-API-11). Both are Should requirements, and both resolve to the same `ResolvedRoute`.

| Target of a request | Resolved by |
|---|---|
| `ModelTarget.Model(reference)` | A route of that one model |
| `ModelTarget.Route(name)` | The tenant's `TenantModelSettings.Routes`, then the host's `IConnectionSource.FindRouteAsync`, then `Prism:Gateway:Routes:<name>`. The first that has the name wins. None: `route.unknown` |
| `ModelTarget.Default(kind)` | The tenant's `TenantModelSettings.Defaults`, then `IConnectionSource.FindDefaultAsync`, then `Prism:Gateway:Defaults:<Kind>`. A default's value is a model reference or a route name. None: `model.unknown`, with a message that says no default is set for the kind |

| Rule | Detail |
|---|---|
| Order | The models of the route in their order, then `ModelRequest.Fallbacks` in theirs. A model that appears twice is kept at its first position |
| One kind | Every model of a route has the kind that was asked for. A route that mixes kinds is invalid configuration |
| Length | At most 5 models, a proposal. A longer route is invalid configuration |
| No nesting | A route names models, not routes |
| Embeddings (GW-RES-4) | A route for embeddings has exactly one model, and a request for an embedding generator with `Fallbacks` is refused with an `ArgumentException`. It is an error in the consumer's code, not a failure of a model |
| A tenant's route | It can name only connections and models that the tenant is permitted. This is checked when the settings are written, and again at resolution |
| Changes | A route or a default in configuration is read through `IOptionsMonitor`. A change applies to requests that start after it |
| What the caller learns | `ModelCallUsage.Model` names the model that answered, and `FailedOver` the models that were tried before it (GW-API-9) |

When a fallback is tried, and when it never is, is in [02](02-call-pipeline.md), section 6.

## 8. Token counting

The gateway counts tokens for a model (GW-CAT-6, a Should). The count is an estimate that is made before a call. What is recorded and charged is always what the provider reported.

```csharp
namespace Prism.Gateway;

public interface ITokenCounter
{
    bool IsApproximate { get; }
    int Count(string text);
    int Count(IEnumerable<ChatMessage> messages, ChatOptions? options = null);      // messages, tool declarations and instructions
}
```

| Counter | Package | Behaviour |
|---|---|---|
| `ApproximateTokenCounter` | The core | One token for every four characters of text, rounded up, plus four tokens for each message and the serialised length of each tool declaration by the same rule. `IsApproximate` is true. It needs no data file and allocates nothing for a string |
| Exact counters | `PrismAI.Gateway.Tokenizers`, added with `AddTokenizers` | A counter for each tokenizer identifier that `Microsoft.ML.Tokenizers` supplies. `IsApproximate` is false for text, and remains true for the framing of messages, which providers do not publish exactly |

`IModelCatalogue.GetTokenCounter(model)` returns the exact counter for the descriptor's `TokenizerId` where one is registered, and the approximate counter otherwise. A host can register a counter of its own for an identifier.

| Used by | For | Which counter |
|---|---|---|
| `RateLimitingChatClient` | The estimate that is reserved before an attempt ([02](02-call-pipeline.md), section 8) | Always the approximate one: the estimate is replaced by the reported usage |
| `BatchingEmbeddingGenerator` | The token limit of one request ([02](02-call-pipeline.md), section 9) | The model's counter |
| A consumer | Keeping history within a model's window. Prism-Agents' context strategy uses it | The model's counter |
| `EstimateCost` | A cost before a call, for a budget check | The caller supplies the counts |

## 9. The provider packages

Version 1.0 supports Anthropic, OpenAI, endpoints that speak OpenAI's protocol, and Ollama (GW-PRV-1). Ollama is the option for models that run locally.

| | `PrismAI.Gateway.Providers.Anthropic` | `PrismAI.Gateway.Providers.OpenAI` | `PrismAI.Gateway.Providers.Ollama` |
|---|---|---|---|
| Builder method | `AddAnthropic` | `AddOpenAI`, and `AddOpenAICompatible(name)` for another endpoint. Each registers a default connection under its name; a compatible connection still names its endpoint in configuration | `AddOllama` |
| Provider identifier | `anthropic` | `openai`, `openai-compatible` | `ollama` |
| Kinds | Chat | Chat, embeddings | Chat, embeddings |
| Built on | The vendor's SDK and its `IChatClient` | The vendor's SDK with `Microsoft.Extensions.AI.OpenAI` | `OllamaSharp`, whose client is an `IChatClient` and an embedding generator |
| Default endpoint | The vendor's | The vendor's. A compatible connection must name its endpoint | `http://localhost:11434`, which needs `AllowInsecureTransport` |
| Credential | An API key, required. The SDK (13.13.0) sends it as `Authorization: Bearer`, not `x-api-key` | An API key, required. Optional for a compatible endpoint | None by default |
| Parameters the SDK cannot send | Temperature and seed (SDK 13.13.0). The chat suite's parameter case is narrowed per provider with `ParametersOnTheWire` | — | — |
| Descriptors | The shipped table | The shipped table. A compatible endpoint has none: the operator's catalogue describes its models | The server's own description of each model: its capabilities, its context length and its embedding size |
| Prompt caching | Reported: tokens read from and written to the cache (GW-RES-8) | Reported: cached input tokens | Not offered |
| Settings | `Version` (the API version header), `Beta` (a list of beta flags) | `Organization`, `Project`, `Quirks:*` | `KeepAlive`, `NumCtx` |

**Endpoints that speak OpenAI's protocol.** They differ from the vendor in ways that are declared on the connection, and each declaration turns a workaround on.

| Setting under `Settings:Quirks` | Default | Effect when set |
|---|---|---|
| `NoTools` | false | The catalogue cannot give a model of this connection `Tools` |
| `NoJsonSchema` | false | `StructuredOutput` cannot be declared. The gateway does not emulate it |
| `NoUsageInStream` | false | The request does not ask for usage in the stream. The usage record then has no token counts and is marked as unpriced, which is never read as zero ([04](04-usage-cost-and-quotas.md), section 4) |
| `ReasoningTag` | none | A tag, such as `think`. Text inside it is delivered as reasoning content and is left out of the answer |

**Conformance (GW-PRV-10).** Each package passes `TCK-MODEL-CHAT`, and `TCK-MODEL-EMBED` where it serves embeddings. For Ollama the suites run against named reference models, which the test strategy pins with their digests ([10](10-test-strategy-and-conformance.md), section 7). A third party's provider is supported when it passes the same suites (GW-EXT-4).

**Reranking.** None of the three packages offers a reranking model in version 1.0. A package that does implements `IRerankModelProvider` and passes `TCK-MODEL-RERANK` (GW-PRV-11, a Should; open question 2 of the requirements).

## 10. Error mapping

A provider package turns every failure into one of a documented set of errors with stable codes, each of which states whether a retry can succeed (GW-PRV-6). The exceptions are in [01](01-solution-structure-and-contracts.md), section 7. A provider throws only the seven of this table.

| What the provider did | Exception | Retryable | Notes |
|---|---|---|---|
| Status 401 or 403; an invalid or missing key | `ModelAuthenticationException` | no | Removes the cached client (section 4) |
| Status 429; an "overloaded" answer | `ModelThrottledException` | yes | `RetryAfter` from the `retry-after` header, or from the provider's rate-limit reset headers |
| No response within the attempt's timeout; status 408 or 504 | `ModelTimeoutException` | yes | The timeout itself is the gateway's cancellation, which the decorator turns into this exception when the caller's own token is not cancelled |
| Status 500, 502 or 503; a connection that could not be made or was reset; a name that did not resolve | `ModelUnavailableException` | yes | |
| Status 400, 404, 413 or 422 | `ModelRequestException` | no | `Detail` carries a stable reason where the provider gives one: `context_length_exceeded`, `model_not_found`, `content_filtered`, `invalid_tool_schema` |
| A body that cannot be parsed; a stream that ends with no finish reason after its first update; a tool call whose arguments are not JSON | `ModelResponseException` | no | A stream that breaks before its first update is `ModelUnavailableException`, and may be retried |
| The provider says the model cannot do what was asked | `ModelCapabilityException` | no | Rare: the gateway's own check comes first (section 6) |
| Anything else | `ModelUnavailableException` | yes | With the SDK's exception as the inner exception |

| Rule | Detail |
|---|---|
| The message is safe | It states the provider, the model, the status and the provider's error type. It holds no credential, no prompt and no response text |
| The provider's request identifier | Kept on the exception as `ProviderRequestId`, and written to the span of the attempt |
| Cancellation | An `OperationCanceledException` whose token is the caller's passes through unchanged |
| One mapping for each package | The mapping is a table in the package, with a test for each row, and `TCK-MODEL-CHAT` drives each row through a scripted endpoint |

## 11. The connection check

A connection can be checked on request: the endpoint is reached and the credential is accepted (GW-PRV-8, a Should).

```csharp
namespace Prism.Gateway;

public sealed record ConnectionCheck
{
    public required string Connection { get; init; }
    public required bool Reachable { get; init; }                       // an answer of any kind came from the endpoint
    public required bool Authenticated { get; init; }                   // the credential was accepted
    public string? ErrorCode { get; init; }                             // the stable code of the failure, such as "model.auth_failed"
    public string? Detail { get; init; }                                // safe to show: no credential, no address inside a tenant's network
    public int? ModelsFound { get; init; }                              // where the provider lists its models
    public required TimeSpan Duration { get; init; }
}
```

| Topic | Design |
|---|---|
| What it does | `IModelProvider.CheckAsync` makes the cheapest authenticated request the provider has: listing its models. It sends no prompt and uses no tokens |
| As the tenant | It runs with the tenant's connection, the tenant's credential, the same transport and the same endpoint guard as a call. It answers for that tenant only |
| Timeout | 10 seconds. A check never retries |
| The result | Always a `ConnectionCheck`. A failure of the provider is a result, not an exception. An exception means the check itself could not run: the connection is unknown, or the caller lacks the permission |
| Who may ask | `IGatewayAdministration.CheckConnectionAsync`, with the permission `gateway.connections.check`. It is audited as `connection.check`, because it makes a call with a tenant's credential ([06](06-tenancy-and-security.md), sections 5 and 10) |
| Other ways in | The command `prism-gateway connections check`, the management route of the server package, and a health check for a named connection ([07](07-hosting-observability-and-operations.md), sections 6 to 8) |
