# Asking for a model

Requirements: section 7.1, `GW-API-*`. Design 01.

You ask `IModelGateway` for a model with a `ModelRequest`, and get back an ordinary Microsoft.Extensions.AI client.

```csharp
public interface IModelGateway
{
    ValueTask<IChatClient> GetChatClientAsync(ModelRequest request, CancellationToken ct);
    ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRequest request, CancellationToken ct);
    ValueTask<IReranker> GetRerankerAsync(ModelRequest request, CancellationToken ct);
}
```

The client is cheap to ask for, so ask for one each unit of work and do not hold it. Behind it, the provider's client is cached per tenant, connection and model.

## The request

| Member | Required | Meaning |
|---|---|---|
| `Tenant` | yes | Whose call this is. Letters, digits, `-`, `_` and `.`, at most 128 characters. An identifier that starts with `$` is the gateway's |
| `Target` | yes | One of `ModelTarget.Model(ModelRef)`, `ModelTarget.Route(name)` or `ModelTarget.Default(ModelKind)`. A `ModelRef` converts to a target implicitly |
| `Use` | yes | `new ModelUse(feature)` with an optional `Lane` (`Interactive` by default, or `Background`) and `Tags` |
| `Fallbacks` | no | Models to try after the target, for chat |
| `Requires` | no | `ModelCapabilities` the call needs, such as `Tools \| StructuredOutput`. A model that lacks one is refused before the call |
| `Deadline` | no | The latest time the call, with its retries and fallbacks, may end |

```csharp
var request = new ModelRequest
{
    Tenant = "acme",
    Target = ModelTarget.Route("summarise"),
    Use = new ModelUse("ticket-summary") { Lane = ModelLane.Background, Tags = new ModelCallTags { RunId = runId, UserId = userId } },
    Requires = ModelCapabilities.StructuredOutput,
    Deadline = time.GetUtcNow().AddSeconds(60),
};
IChatClient chat = await gateway.GetChatClientAsync(request, ct);
```

`ModelRequest.For("openai/gpt-4o", feature: "x")` is the short form for a single-tenant host: it uses the tenant `default`.

## What can go wrong when you ask

These failures come when you ask for the client, before any call:

| Code | Why |
|---|---|
| `model.unknown`, `connection.unknown`, `route.unknown` | The tenant has no such model, connection or route. Another tenant's thing is unknown too, not forbidden |
| `model.not_permitted` | The tenant's settings do not permit the model or connection. Also a cost quota with an unpriced model |
| `model.capability_missing` | The model does not declare what `Requires` asks for |
| `endpoint.blocked` | A tenant's endpoint did not pass the guard |
| `gateway.unavailable` | The tenant's settings, its connection source or a secret could not be read in time |

Every failure is a `ModelException` with a stable `Code`, a `Retryable` flag and an optional `ProviderRequestId`. See [error codes](../reference/error-codes.md).

## What you get back

- **A chat client.** `GetResponseAsync` and `GetStreamingResponseAsync` work as with any `IChatClient`. You can wrap it with Microsoft.Extensions.AI's `FunctionInvokingChatClient`; the gateway itself never invokes a tool.
- **An embedding generator.** It splits a large input list into batches the provider accepts and returns the vectors in input order. It never falls back to another model, because vectors of two models do not mix.
- **A reranker.** `RerankAsync(query, documents, topN, ct)` returns scores in descending order.

The gateway's account of a call is attached to the result:

```csharp
var response = await chat.GetResponseAsync(messages, cancellationToken: ct);
ModelCallUsage? usage = response.GetGatewayUsage();   // model used, attempts, tokens, cost, price version, duration
```

In a stream, the usage is on the last update (`update.GetGatewayUsage()`). That update carries no `MessageId`, so it does not merge into the message's other updates.

## Asking without naming a model

- `ModelTarget.Default(ModelKind.Chat)` uses the tenant's default for the kind, else the deployment's (`Prism:Gateway:Defaults:Chat`).
- A route name is resolved the same way: the tenant's routes first, then the deployment's (`Prism:Gateway:Routes:<name>`).

## Listing and describing models

`IModelCatalogue.ListModelsAsync(tenant, connection, ct)` and `DescribeAsync(tenant, model, ct)` answer what a tenant can use. See [the catalogue](catalogue.md).
