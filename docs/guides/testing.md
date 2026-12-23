# Testing

Requirements: section 7.11, `GW-TST-*`. Design 10.

`PrismAI.Gateway.Testing` lets a product test its own code against the real gateway, with scripted models, a fake clock and in-memory stores. No network, no key and no container are needed.

## The test host

```csharp
await using var host = await GatewayTestHost.Create()
    .WithModel("chat-1", new ScriptedResponse { Text = "a summary", Usage = new() { InputTokenCount = 12, OutputTokenCount = 3, TotalTokenCount = 15 } })
    .WithPrices("chat-1", inputPerMillion: 1m, outputPerMillion: 2m)
    .WithQuota("tenant-a", new TenantQuotas { TokensPerDay = 1000 })
    .BuildAsync();

IChatClient chat = await host.ChatAsync("chat-1");          // a request for host's tenant, "tenant-a" by default
var response = await chat.GetResponseAsync("Summarise this.");
await host.FlushAsync();                                    // the recorder writes its batch

response.GetGatewayUsage()!.Cost.Should().Be(0.000018m);
host.Provider.ChatClient("chat-1").Calls.Should().Be(1);
```

| Builder method | Does |
|---|---|
| `WithModel(model, script...)` | A model on the `scripted` connection, answering from the script in order. `Repeat = true` keeps answering with the last response |
| `WithModels(declare)` | Declares several models, embeddings and rerankers |
| `WithTenant`, `WithTenantSettings`, `WithQuota`, `WithPrices` | Set-up per tenant |
| `WithSetting(key, value)` | Any `Prism:Gateway:` key, without the prefix |
| `WithServices`, `WithGateway` | Replace a host interface, or add a provider |
| `Grant(permissions...)` | Lets `GatewayTestHost.Operator` call management operations |
| `WithCassette(model, cassette)` | Replays a recorded conversation; see below |
| `StartingAt(time)` | The fake clock's start. `host.Time` advances it |

A `ScriptedResponse` can return:

- Text, reasoning, tool calls, usage and a finish reason.
- A delay, or a stream in chunks with a delay between updates.
- A stream cut off after some updates (`BreakAfterUpdates`), or one that fails part way (`StreamFailure`, `FailAfterUpdates`).
- A failure (`Failure`): any of the provider exceptions, with a `Retry-After`.

So you can test your code's handling of throttling, fallbacks and deadlines without a provider.

## Record and replay

A `Cassette` records the requests and responses of a real provider once, in a readable file, and replays them in tests. A cassette passes the redactor before it is written, and an exchange that looks like it holds a secret (a provider API key, a bearer token) stops the recording.

```csharp
var cassette = await Cassette.LoadAsync("cassettes/summarise.json");
await using var host = await GatewayTestHost.Create().WithCassette("chat-1", cassette).BuildAsync();
```

A request that is not on the cassette fails with `CassetteMissException`, which shows the difference from the nearest recorded request, so a changed prompt is noticed.

## Test doubles for your own code

Code that takes an `IModelGateway` can be given one from the test host (`host.Gateway`). Code that takes an `IChatClient` can be given a `ScriptedChatClient` directly. `HashEmbeddingGenerator` returns stable vectors from the text's hash, so retrieval tests can run without a model.

## Conformance

A provider or a store adapter of your own is proved by the suites of `PrismAI.Gateway.Conformance`. See [writing a provider](writing-a-provider.md) and [writing a store adapter](writing-a-store-adapter.md).

## The gateway's own tests

The gateway's own tests are tagged with a `Category` trait: Unit, Component, Conformance, Integration, Security and Samples.

- `./build.ps1 test-unit` and its siblings run one tier.
- The integration tier starts PostgreSQL 17 in a container.
- `./build.ps1 verify` runs the build, the architecture rules and the probe of Microsoft.Extensions.AI.
