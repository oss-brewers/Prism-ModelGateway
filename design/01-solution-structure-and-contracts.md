# 01 — Solution Structure and Contracts

> **Revised 2026-12-23:** section 6 (one validator for every section) and section 7 (`ProviderRequestId` and `Detail` on `ModelException`), to match the built component ([implementation/STATUS.md](../implementation/STATUS.md), section 4).

This document specifies how Prism Gateway is divided into packages, what each may depend on, how a host composes them, and the contracts that every other document builds on: how a consumer asks for a model, how a provider plugs in, the error model, and the conventions for configuration and versions. It satisfies section 6 of the [requirements](../requirements/system-requirements.md), and sections 7.1, 7.11 and 7.13 in part.

The system view is in the [architecture document](../architecture/prism-gateway-architecture.md). Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations.

## 1. Names

| Kind | Form | Example |
|---|---|---|
| Package | `PrismAI.Gateway`, then the area | `PrismAI.Gateway.Providers.OpenAI` |
| Assembly and root namespace | `Prism.Gateway`, then the area | `Prism.Gateway.Providers.OpenAI` |
| Configuration | Keys under `Prism:Gateway:` | `Prism:Gateway:Retry:MaxAttempts` |
| Database | Schema `prism_gateway`, roles `prism_gateway_owner` and `prism_gateway_app` | |
| Telemetry | Source and meter `Prism.Gateway`; metrics `prism.gateway.*`; service name `prism-gateway` where it runs as a host of its own | |
| Command-line tool | `prism-gateway` | |

These follow the suite contract (GW-PLT-8), and the forms that Prism AI Workflow (`PrismAI.Workflow`, `Prism.Workflows`) and Prism-Agents (`PrismAI.Agents`, `Prism.Agents`) use.

## 2. Packages

| Package | Contains | Depends on, beyond the abstractions | In 1.0 |
|---|---|---|---|
| `PrismAI.Gateway.Abstractions` | Every interface and record of this document and of [03](03-providers-and-catalogue.md) to [06](06-tenancy-and-security.md), and the error model | `Microsoft.Extensions.AI.Abstractions`, the .NET hosting abstractions | yes |
| `PrismAI.Gateway` | The engine: the two pipelines and their decorators, the catalogue, the client cache, the usage recorder, quotas, the in-memory stores, the approximate token counter, health checks | `Microsoft.Extensions.AI` | yes |
| `PrismAI.Gateway.Providers.Anthropic` | The Anthropic provider: chat | The vendor's SDK | yes |
| `PrismAI.Gateway.Providers.OpenAI` | The OpenAI provider, and endpoints that speak its protocol: chat and embeddings | The vendor's SDK, `Microsoft.Extensions.AI.OpenAI` | yes |
| `PrismAI.Gateway.Providers.Ollama` | The Ollama provider: chat and embeddings | `OllamaSharp` | yes |
| `PrismAI.Gateway.Stores.PostgreSql` | The PostgreSQL stores and their migrations | `Npgsql` | yes |
| `PrismAI.Gateway.Testing` | The scripted chat model, the deterministic embedding generator, record and replay, test doubles | — | yes |
| `PrismAI.Gateway.Conformance` | The conformance suites | `PrismAI.Gateway.Testing`, the test framework | yes |
| `PrismAI.Gateway.Cli` | The `prism-gateway` tool | `PrismAI.Gateway.Stores.PostgreSql` | Should |
| `PrismAI.Gateway.Server` | Chat and embeddings over HTTP, and the management routes | ASP.NET Core | Should |
| `PrismAI.Gateway.Tokenizers` | Exact token counters | `Microsoft.ML.Tokenizers` | Should |

A deployment that keeps a ledger needs the migrations applied, so the tool's `migrate` command is needed wherever the PostgreSQL stores are used. A suite migrator, or the tool of Prism-Agents, can apply the same migration set ([05](05-data-design.md), section 6).

## 3. Dependency rules

An architecture test project enforces each rule and fails the build when one is broken.

| # | Rule | Requirement |
|---|---|---|
| 1 | `Prism.Gateway.Abstractions` references `Microsoft.Extensions.AI.Abstractions` and the .NET hosting abstractions, and nothing else | GW-PLT-3 |
| 2 | `Prism.Gateway` adds `Microsoft.Extensions.AI`. It references no provider SDK, no database driver, no web framework, no Agent Framework package and no package of a Prism product | GW-PLT-3 |
| 3 | A provider or a store package references the abstractions, the core where it must, and its own dependency. Such packages do not reference one another, with two stated exceptions: the conformance suites use the testing package, and the tool uses the PostgreSQL stores | GW-EXT-1 |
| 4 | No package references a preview package, and no experimental type appears in a public signature | GW-PLT-4 |
| 5 | A chat model is an `IChatClient` and an embedding model is an `IEmbeddingGenerator<string, Embedding<float>>`. No package declares an interface that stands in for one of these | GW-PLT-2 |
| 6 | Every public member that returns a task, or an asynchronous sequence, takes a cancellation token | GW-PLT-7 |
| 7 | Banned outside the places that own them: creating an `HttpClient` or a socket, reading the system clock, writing to the console | GW-SEC-3, GW-TST-3 |
| 8 | Only the client cache calls a provider's factory. Nothing else in the core makes a provider's client | GW-TEN-3 |

Dependencies point down. The three Prism products depend on the gateway, and the gateway depends on none of them (decision G3).

## 4. Asking for a model

```csharp
namespace Prism.Gateway;

public interface IModelGateway
{
    ValueTask<IChatClient> GetChatClientAsync(ModelRequest request, CancellationToken ct);
    ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRequest request, CancellationToken ct);
    ValueTask<IReranker> GetRerankerAsync(ModelRequest request, CancellationToken ct);            // GW-PRV-11, a Should
}

public sealed record ModelRequest
{
    public required string Tenant { get; init; }                       // the tenant id of the suite contract
    public required ModelTarget Target { get; init; }                  // a model, a route, or the default of a kind
    public required ModelUse Use { get; init; }
    public IReadOnlyList<ModelRef> Fallbacks { get; init; } = [];      // tried in order after the target (GW-API-10)
    public ModelCapabilities Requires { get; init; }                   // refused before any call when the model lacks one (GW-CAT-4)
    public DateTimeOffset? Deadline { get; init; }                     // no retry, wait or fallback goes beyond it (GW-API-8)
}

public readonly record struct ModelRef(string Connection, string Model)       // text form "connection/model"
{
    public static ModelRef Parse(string text);
}

public abstract record ModelTarget
{
    public sealed record Model(ModelRef Reference) : ModelTarget;
    public sealed record Route(string Name) : ModelTarget;
    public sealed record Default(ModelKind Kind) : ModelTarget;
    public static implicit operator ModelTarget(ModelRef reference);
}

public sealed record ModelUse(string Feature)                          // what the call serves: "agents.run", "rag.ingest.embed"
{
    public ModelLane Lane { get; init; } = ModelLane.Interactive;
    public ModelCallTags Tags { get; init; } = ModelCallTags.None;
}

public enum ModelLane { Interactive, Background }
public enum ModelKind { Chat, Embedding, Rerank }

public sealed record ModelCallTags
{
    public static ModelCallTags None { get; } = new();
    public string? RunId { get; init; }
    public string? SessionId { get; init; }
    public string? UserId { get; init; }
    public string? Agent { get; init; }
    public int? Step { get; init; }
    public string? ResourceId { get; init; }
    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();
}
```

| Rule | Detail |
|---|---|
| The tenant is a string | The suite contract gives the three products one tenant identifier, and each has a type of its own for it. The gateway sits beneath all three, so it takes the identifier as text and checks that it is not empty (GW-TEN-1) |
| A request is cheap | `GetChatClientAsync` returns a thin client for this request over parts that are cached: the provider's client and the decorators that hold no state of a call ([02](02-call-pipeline.md), section 2). A consumer asks once for each call, or once for each unit of work, as suits it (GW-API-4) |
| Tags travel with the client | They are fixed when the client is asked for. A consumer whose tags change from call to call, such as a step index, asks for a client for each call |
| The client is the framework's | What comes back is an `IChatClient`, which can be used wherever one is accepted: in an Agent Framework agent, in a workflow node and in application code (GW-PLT-1). A consumer wraps it with decorators of its own, in the usual way of `Microsoft.Extensions.AI` (GW-API-7). Prism-Agents puts its run budget, its step journal and the function-invoking client above it |
| A request that cannot be served is refused at once | An unknown connection or model, a model the tenant may not use, a missing capability: each is an exception from `GetChatClientAsync`, before any provider is called |

**What a call gives back (GW-API-9).** The response is the provider's, with one addition. `ChatResponse.AdditionalProperties` carries a `ModelCallUsage` under the key `GatewayKeys.Usage`, and `response.GetGatewayUsage()` reads it. In a stream it arrives on the last update.

```csharp
public sealed record ModelCallUsage
{
    public required ModelRef Model { get; init; }                      // the model that answered
    public IReadOnlyList<ModelRef> FailedOver { get; init; } = [];     // the models that were tried before it
    public required int Attempts { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CachedInputTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long ReasoningTokens { get; init; }
    public decimal? Cost { get; init; }                                // null when the model has no price (GW-USE-2)
    public string? Currency { get; init; }
    public string? PriceVersion { get; init; }
    public required TimeSpan Duration { get; init; }
}
```

**The catalogue.** A consumer that wants to know about a model before it uses one asks the catalogue (GW-CAT-3).

```csharp
public interface IModelCatalogue
{
    ValueTask<ModelDescriptor> DescribeAsync(string tenant, ModelRef model, CancellationToken ct);
    ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct);
    ValueTask<ResolvedRoute> ResolveAsync(string tenant, ModelTarget target, IReadOnlyList<ModelRef> fallbacks, CancellationToken ct);
    ITokenCounter GetTokenCounter(ModelDescriptor model);
    decimal? EstimateCost(ModelDescriptor model, long inputTokens, long outputTokens);
}

[Flags] public enum ModelCapabilities
{
    None = 0, Streaming = 1, Tools = 2, ParallelToolCalls = 4, StructuredOutput = 8,
    ImageInput = 16, FileInput = 32, Reasoning = 64, PromptCaching = 128
}

public sealed record ModelDescriptor(ModelRef Reference, ModelKind Kind, ModelCapabilities Capabilities,
    int? ContextWindow = null, int? MaxOutputTokens = null, int? EmbeddingDimensions = null, string? TokenizerId = null);

public sealed record ResolvedRoute(IReadOnlyList<ModelDescriptor> Models);    // the target first, then the fallbacks
```

[03](03-providers-and-catalogue.md) specifies where a descriptor comes from, and the provider interface.

## 5. Composition

The gateway integrates with the .NET generic host: services through dependency injection, settings from .NET configuration, logs through `ILogger` (GW-PLT-6).

```csharp
public static PrismGatewayBuilder AddPrismGateway(this IServiceCollection services,
    IConfiguration? configuration = null, Action<PrismGatewayOptions>? configure = null);
```

`AddPrismGateway` registers the engine with the in-memory stores, the configuration secret provider and an authorizer that grants nothing. That is a working gateway with no external service other than a model provider (GW-DX-1). Each later call on the builder replaces or adds one thing. A second call of `AddPrismGateway` in the same process adds nothing: Prism-Agents, Prism-RAG and a host's own code share one registration (GW-PLT-12).

**The quick start (GW-DX-3).** A working chat client in fewer than 10 lines of application code:

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddPrismGateway(builder.Configuration, o => o.Tenancy.SingleTenant())
    .AddAnthropic();

using var host = builder.Build();
var gateway = host.Services.GetRequiredService<IModelGateway>();
IChatClient chat = await gateway.GetChatClientAsync(ModelRequest.For("anthropic/claude-sonnet-5-5", feature: "quickstart"), default);
Console.WriteLine(await chat.GetResponseAsync("Say hello in three words."));
```

`ModelRequest.For` fills the tenant with the default tenant of a single-tenant host. The model's credential is read from configuration by the default secret provider.

| Builder method | Adds or replaces | Package |
|---|---|---|
| `AddAnthropic`, `AddOpenAI`, `AddOllama` | A provider, and a connection of the same name unless one is named | The provider packages |
| `AddModelProvider<T>` | A third party's provider (GW-PRV-2) | — |
| `AddPostgreSqlStores` | The ledger, the quota counters and the tenant settings store | `Stores.PostgreSql` |
| `UseSecretProvider<T>`, `UseAuthorizer<T>`, `UseEndpointGuard<T>`, `UseRedactor<T>`, `UseAuditSink<T>` | A host interface of [06](06-tenancy-and-security.md) | — |
| `UseConnectionSource<T>` | The host's own source of connections, models and defaults (GW-PRV-5) | — |
| `AddUsageSink<T>` | A sink for usage records (GW-USE-8) | — |
| `AddTokenizers` | Exact token counters | `Tokenizers` |

## 6. Configuration and validation

| Rule | Detail |
|---|---|
| One root | Every key is under `Prism:Gateway:`. [07](07-hosting-observability-and-operations.md), section 5 lists the sections |
| Options | Each section binds to an options class. One validator checks every section: at start-up it throws `GatewayConfigurationException` with every error, so whichever service reads the options first reports them. A reload at run time that fails validation is logged and never fails a call, and the price table keeps the table in effect ([04](04-usage-cost-and-quotas.md), section 4) |
| Errors name the setting and the fix (GW-EXT-5) | A failed validation says which key, what value it found, and what would be valid: "`Prism:Gateway:Connections:local:Endpoint` is `http://localhost:11434`, which is plain text. Use an `https` endpoint, or set `Prism:Gateway:Connections:local:AllowInsecureTransport` to true." |
| Never during a call | A setting that is wrong is found when the host starts, or when a tenant's settings are written. A call does not fail on a malformed setting |
| Changes at run time | The price table, the catalogue's corrections, routes and a tenant's settings take effect without a restart. Everything else is read at start-up |

## 7. The error model

A failure is one of a documented set of exceptions with stable codes. Each states whether a retry can succeed (GW-EXT-3, GW-PRV-6).

```csharp
namespace Prism.Gateway;

public abstract class ModelException : Exception
{
    public string Code { get; }                 // stable
    public bool Retryable { get; }
    public TimeSpan? RetryAfter { get; }
    public ModelRef? Model { get; }
    public string? ProviderRequestId { get; set; }   // settable, so that a provider's error map can stamp an exception it made
    public string? Detail { get; set; }              // safe to show
}
```

| Exception | Code | Raised when | A retry can succeed |
|---|---|---|---|
| `ModelAuthenticationException` | `model.auth_failed` | The provider refused the credential | no |
| `ModelThrottledException` | `model.rate_limited` | The provider, or the gateway's own rate limit, refused for load | yes, after the delay |
| `ModelTimeoutException` | `model.timeout` | No answer in time | yes |
| `ModelUnavailableException` | `model.unavailable` | A server error, or the connection failed | yes |
| `ModelRequestException` | `model.bad_request` | The provider refused the request as invalid | no |
| `ModelResponseException` | `model.bad_response` | A response that cannot be read, or a stream that was cut off (GW-RES-7) | no |
| `ModelCapabilityException` | `model.capability_missing` | The model does not declare what the request needs | no |
| `ModelUnknownException` | `model.unknown`, `connection.unknown`, `route.unknown` | The reference names nothing the tenant has | no |
| `ModelNotPermittedException` | `model.not_permitted` | The tenant may not use the model or the connection | no |
| `QuotaExceededException` | `quota.exceeded` | A tenant's quota is used up. It names the quota and when to retry | yes, at that time |
| `EndpointBlockedException` | `endpoint.blocked` | A tenant's endpoint did not pass the guard, or no guard is registered | no |
| `GatewayUnavailableException` | `gateway.unavailable` | A check could not be evaluated: settings, quota or the store (GW-SEC-9) | yes |
| `GatewayForbiddenException` | `gateway.forbidden` | A management operation without its permission | no |
| `GatewayConfigurationException` | `gateway.configuration` | Invalid configuration, found at start-up or when settings are written | no |

A provider package throws only the first seven. It never lets an SDK's exception escape. The codes are constants in the abstractions package, and a test fails when one is removed or renamed. Prism-Agents reports the `model.*` codes unchanged in a run's result.

## 8. Conventions of the public API

| Topic | Rule |
|---|---|
| Language | C# on .NET 10, nullable reference types on, warnings as errors |
| Types | `sealed` unless designed for inheritance. Data is a `record` with `required` and `init` members |
| Asynchrony | `ValueTask` on paths that often complete at once, `Task` otherwise, `IAsyncEnumerable` for a stream. The cancellation token is the last parameter (GW-PLT-7) |
| Time | `TimeProvider`, injected. Nothing reads the system clock, so every timeout, backoff and period can be tested without waiting |
| Serialisation | `System.Text.Json` with source-generated contexts |
| Documentation | Every public type and member has a documentation comment. A missing one is a build error (GW-NFR-MNT-2) |
| Analyzers | The .NET analyzers at the latest level, the public-API analyzer with checked-in baselines, the banned-API analyzer with the list of section 3 |
| Versions | Semantic versioning. The public API changes incompatibly only in a major release. A deprecated member keeps working for at least twelve months (GW-EXT-2) |

## 9. Platform and versions

| Requirement | Design |
|---|---|
| GW-NFR-MNT-3 | Packages target .NET 10. Every release is tested on each .NET version that Microsoft supports when it ships |
| GW-NFR-PRT-1 | Windows, Linux and macOS, and a Linux container |
| GW-PLT-5 | Each release states the range of `Microsoft.Extensions.AI` versions it supports, and its pipeline runs the tests against the lowest and the highest. The suite release names one version for all its products |
| GW-PLT-4 | The core depends on stable releases only. `Microsoft.Extensions.AI` marks its own failover client and its reducing client as experimental; the gateway uses neither |
| GW-PLT-11 | A probe project compiles and runs against the pinned version and fails the build when a type, a member or a behaviour that the design relies on has changed ([10](10-test-strategy-and-conformance.md), section 6) |

The pinned version of every dependency is in the architecture document, section 9.

## 10. Licence and distribution

| Requirement | Design |
|---|---|
| GW-NFR-LIC-1 | Source and packages are under the Apache License 2.0. The repository has `LICENSE` and `NOTICE`, and every package declares the licence expression `Apache-2.0` |
| GW-NFR-LIC-2 | A build step fails on a dependency, direct or transitive, whose licence is not on the allow-list |
| GW-NFR-LIC-3 | Each release includes `THIRD-PARTY-NOTICES`, generated from the resolved dependency graph |
| GW-NFR-SEC-1 | Packages are signed and carry a bill of materials |
