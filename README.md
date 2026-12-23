# Prism Gateway

The model access layer of the Prism AI suite: one library through which Prism-Agents, Prism-RAG and Prism AI Workflow reach models. A caller asks `IModelGateway` for a model, a route or a default, and gets an ordinary `IChatClient` (or `IEmbeddingGenerator`, or `IReranker`) back. Behind it, the gateway does:

- **Resolution and policy:** connections, the catalogue, routes and per-tenant settings.
- **The call pipeline:** retry, fallback, deadlines, rate limits with lanes, and capability checks.
- **Accounting:** usage and cost for each call, quotas, and a ledger.
- **Tenancy and management:** tenant isolation, authorised and audited management operations.

The documentation for users and operators is in [docs](docs/index.md), and the security policy in [SECURITY.md](SECURITY.md). The specification is in [requirements](../design/Prism-Gateway/product/requirements/system-requirements.md), [architecture](../design/Prism-Gateway/architecture/prism-gateway-architecture.md) and [design](../design/Prism-Gateway/design/README.md). The plan, and where each work package stands, is in [implementation](../design/Prism-Gateway/implementation/README.md) and [implementation/STATUS.md](../design/Prism-Gateway/implementation/STATUS.md).

## Quick start

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddPrismGateway(builder.Configuration, o => o.Tenancy.SingleTenant()).AddAnthropic();
using var host = builder.Build();
var gateway = host.Services.GetRequiredService<IModelGateway>();
IChatClient chat = await gateway.GetChatClientAsync(ModelRequest.For("anthropic/claude-sonnet-5-5", feature: "quickstart"), default);
Console.WriteLine(await chat.GetResponseAsync("Say hello in three words."));
```

The key is read from `Prism:Gateway:Secrets:anthropic`. [samples/QuickStart](samples/QuickStart) runs this code, with a scripted model when no key is set.

**Storage.** PostgreSQL is the SQL backend, and the default of every shipped host: the reference host, the `prism-gateway` tool and the integration tests. In your own host, add `.AddPostgreSqlStores()` and set `Prism:Gateway:Stores:PostgreSql:ConnectionString`. Prepare the database once with `prism-gateway migrate`. With no store added, the library keeps its usage, quotas and settings in memory, in one process, which suits development and tests.

## Layout

| Folder | Content |
|---|---|
| `src/Prism.Gateway.Abstractions` | The contracts: requests, providers, host interfaces, usage, stores, management, the error model, the builder |
| `src/Prism.Gateway` | The engine: options, connections, catalogue, resolution, the client cache, the transport, the three pipelines, rate limits, usage and cost, the recorder, quotas, tenancy, in-memory stores, management, audit, telemetry, health checks |
| `src/Prism.Gateway.Providers.*` | Anthropic, OpenAI (and endpoints that speak its protocol), Ollama |
| `src/Prism.Gateway.Stores.PostgreSql` | The schema `prism_gateway` with row-level security, the migrator, the stores |
| `src/Prism.Gateway.Tokenizers` | Exact token counters (`o200k_base`, `cl100k_base`) |
| `src/Prism.Gateway.Testing` | Scripted models, test doubles, record and replay, `GatewayTestHost` |
| `src/Prism.Gateway.Conformance` | The suites `TCK-MODEL-CHAT`, `-EMBED`, `-RERANK`, `TCK-GATEWAY-STORE`, `-TENANCY`, and the connection-source suite |
| `src/Prism.Gateway.Server`, `src/Prism.Gateway.Host` | OpenAI-shaped routes and management routes over HTTP, and the reference host |
| `src/Prism.Gateway.Cli` | The `prism-gateway` tool |
| `tests/` | One test project for each source project, plus architecture, probe, integration (PostgreSQL in a container), security and sample tests |
| `samples/` | The quick start, and a third party's provider proved by the chat suite |

## Building and testing

You need .NET SDK 11.0.1xx (global.json pins 11.0.100). The integration tests also need a container engine (Docker); they start PostgreSQL 17 themselves.

```powershell
./build.ps1 build                 # warnings are errors
./build.ps1 test-unit             # also: test-component, test-conformance, test-security, test-samples
./build.ps1 test-integration      # PostgreSQL in a container
./build.ps1 verify                # build, architecture rules, the probe of Microsoft.Extensions.AI
dotnet test --solution Prism.Gateway.slnx   # everything
```

Every test is tagged with a `Category` trait (Unit, Component, Conformance, Integration, Security, Samples), so you can run one tier at a time.
