# Prism Gateway

Prism Gateway is the model access layer of the Prism AI suite. Your code asks `IModelGateway` for a model and gets an ordinary `IChatClient`, `IEmbeddingGenerator<string, Embedding<float>>` or `IReranker` back. Behind that client, the gateway handles:

- **Resolution:** connections, credentials, the catalogue, routes and each tenant's settings.
- **Resilience:** retry, fallback, deadlines and rate limits.
- **Accounting:** usage and cost for each call, quotas and the ledger.
- **Tenancy and management:** tenant isolation, and management operations that are authorised and audited.

## Install

The packages target .NET 10.

```powershell
dotnet add package PrismAI.Gateway                     # the engine; brings PrismAI.Gateway.Abstractions
dotnet add package PrismAI.Gateway.Providers.Anthropic # and/or .OpenAI, .Ollama
dotnet add package PrismAI.Gateway.Stores.PostgreSql   # for usage, quotas and settings that survive a restart
```

Other packages:

| Package | Use |
|---|---|
| `PrismAI.Gateway.Tokenizers` | Exact token counts for OpenAI models |
| `PrismAI.Gateway.Testing` | Scripted models and test hosts |
| `PrismAI.Gateway.Conformance` | The suites that prove a provider or a store adapter |
| `PrismAI.Gateway.Server` | The OpenAI-shaped HTTP routes |
| `PrismAI.Gateway.Cli` | The `prism-gateway` tool |

## Quick start

Every quick start uses the same five lines. Only the provider registration and the secret change.

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddPrismGateway(builder.Configuration, o => o.Tenancy.SingleTenant()).AddAnthropic();
using var host = builder.Build();
var gateway = host.Services.GetRequiredService<IModelGateway>();
IChatClient chat = await gateway.GetChatClientAsync(ModelRequest.For("anthropic/claude-sonnet-5-5", feature: "quickstart"), default);
Console.WriteLine(await chat.GetResponseAsync("Say hello in three words."));
```

`ModelRequest.For` asks for the default tenant of a single-tenant host. A model reference is `connection/model`. `AddAnthropic()` registers the provider and a connection named `anthropic`. The connection's credential is the secret of the same name.

| Provider | Registration | Secret and settings | Model reference |
|---|---|---|---|
| Anthropic | `.AddAnthropic()` | `Prism__Gateway__Secrets__anthropic` = your API key | `anthropic/claude-sonnet-5-5` |
| OpenAI | `.AddOpenAI()` | `Prism__Gateway__Secrets__openai` = your API key | `openai/gpt-4o` |
| An OpenAI-compatible endpoint | `.AddOpenAICompatible("local")` | `Prism:Gateway:Connections:local:Endpoint` = the base address; `...:Credential` names a secret, if the endpoint needs one | `local/<model>` |
| Ollama | `.AddOllama()` | No key. Set `Prism:Gateway:Connections:ollama:AllowInsecureTransport` = `true`, because `http://localhost:11434/` is plain HTTP | `ollama/llama3.2` |

`AddOpenAICompatible("local")` adds the connection `local` on the provider `openai-compatible`; configuration gives it its endpoint, which it has no default for. The operator also has to tell the gateway each model it serves, under `Prism:Gateway:Catalogue:local/<model>:Kind`. See [the catalogue](guides/catalogue.md).

[samples/QuickStart](../samples/QuickStart) runs this code. With no key set, it answers from a scripted model.

**Storage.** With no store added, usage, quotas and settings are kept in memory, in one process. That suits development and tests. For anything you deploy, add `.AddPostgreSqlStores(builder.Configuration)` and prepare the database once with `prism-gateway migrate`. See [storage](guides/storage.md).

## Concepts

| Concept | What it is |
|---|---|
| **Tenant** | Whose call this is. Every request names one, and nothing is ambient. A single-tenant host uses the tenant `default` |
| **Connection** | A provider with an endpoint, a credential and settings. A connection belongs to the deployment (configuration) or to a tenant (its settings) |
| **Model reference** | `connection/model`, such as `openai/gpt-4o` |
| **Catalogue** | What each model is: kind, capabilities, context window, tokenizer. It is built from the provider's shipped table, the provider's own answer and the operator's corrections |
| **Route** | A named, ordered list of models. A chat call falls back along it; an embedding call never does |
| **Default** | The model or route of a kind (`Chat`, `Embedding`, `Rerank`) that a request can ask for without naming one |
| **Feature** and **lane** | What a call serves (for usage and limits), and whether a user waits for it (`Interactive`) or not (`Background`) |
| **Tags** | Run, session, user, agent, step and resource, carried onto usage records |
| **Usage record** | One per call: tokens, cost, price version, outcome. It is written to the ledger and sent to the sinks |
| **Quota** | A tenant's limit on tokens or cost in a UTC day or month |
| **Management operation** | Reading or changing a tenant's settings and quotas, reading usage, checking a connection, exporting or deleting a tenant. Each takes the caller, is authorised through the host's `IGatewayAuthorizer`, and is audited |

What the pipeline does with a call, from the outside in:

1. The quota check and the deadline.
2. Fallback along a route.
3. Usage metering.
4. Retry.
5. Redaction (optional).
6. Telemetry.
7. The rate limit.
8. The provider's client.

[Resilience](guides/resilience.md) gives the details.

## Where next

- **Guides:**
  - [Asking for a model](guides/asking-for-a-model.md)
  - [Connections and credentials](guides/connections-and-credentials.md)
  - [The catalogue](guides/catalogue.md)
  - [Resilience](guides/resilience.md)
  - [Usage, cost and quotas](guides/usage-cost-and-quotas.md)
  - [Tenancy](guides/tenancy.md)
  - [Security](guides/security.md)
  - [Storage](guides/storage.md)
  - [Observability](guides/observability.md)
  - [Testing](guides/testing.md)
  - [Serving over HTTP](guides/serving-over-http.md)
  - [Writing a provider](guides/writing-a-provider.md)
  - [Writing a store adapter](guides/writing-a-store-adapter.md)
- **Reference, generated from the source:**
  - [Public API](reference/api/index.md): every package's public types and members, from the documentation comments
  - [Error codes](reference/error-codes.md)
  - [Configuration keys](reference/configuration.md)
  - [Telemetry](reference/telemetry.md)
  - [Permissions and audit](reference/permissions-and-audit.md)
  - [Inventories](reference/inventories.md): failing closed, timeouts, egress
  - [Layers of isolation](reference/isolation-layers.md)
  - [HTTP routes](reference/openapi.json): the OpenAPI document of the model and management routes
- **[Operations](operations.md):** deployment, migration, credentials, prices, usage, quotas, health.
- **[Security policy](../SECURITY.md):** how to report a vulnerability.

The reference pages are regenerated with `python design/Prism-Gateway/tools/prism-gateway-docs.py`, run from the Prism-AI monorepo's root. With `--check` it fails when one is stale.
