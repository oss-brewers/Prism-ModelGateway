# Writing a provider

Requirements: `GW-PRV-2`, section 7.2. Design 03 §1. A worked example is [samples/ThirdPartyProvider](../../samples/ThirdPartyProvider).

A provider package adds a model vendor without changing the gateway. It references only `PrismAI.Gateway.Abstractions`.

## The contract

```csharp
public interface IModelProvider
{
    string Id { get; }                                        // the value of a connection's Provider
    IReadOnlySet<ModelKind> Kinds { get; }
    ConnectionSchema Schema { get; }                          // its settings, whether a credential is required, its default endpoint
    IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection);
    ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct);
    ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct);
    ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct);
}

public interface IChatModelProvider : IModelProvider { IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model); }
public interface IEmbeddingModelProvider : IModelProvider { IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model); }
public interface IRerankModelProvider : IModelProvider { IReranker CreateReranker(ConnectionContext connection, ModelDescriptor model); }
```

A `ConnectionContext` holds what the client needs:

- The tenant.
- The connection's name, endpoint and settings.
- The credential, as a `SecretValue`.
- The transport, an `HttpMessageHandler`.
- A `TimeProvider`.

## Obligations

The gateway relies on every provider to:

1. **Send every request through `ConnectionContext.Transport`.** Use `ProviderHttp.CreateClient(connection)`. The transport enforces TLS, the guard's checked address and no redirects. Never make an `HttpClient` of your own.
2. **Not retry, and set no timeout of its own.** The gateway does both. Turn off the vendor SDK's retries and timeouts.
3. **Map every failure.** Use a `ProviderErrorMap` and derive the client from `ErrorMappingChatClientBase`. Only the gateway's seven provider exceptions may leave the package: `ModelAuthenticationException`, `ModelThrottledException` (with `Retry-After`), `ModelTimeoutException`, `ModelUnavailableException`, `ModelRequestException`, `ModelResponseException` and `ModelCapabilityException`. Set `ProviderRequestId` when the vendor sends one.
4. **Report usage in one form.** Cache counts are part of the input count, and reasoning is part of the output count. Report "unknown" when the vendor does not say; never report zero instead.
5. **Raise `ModelResponseException` for a stream cut off** after its first update. `ErrorMappingChatClientBase` does this for you.
6. **Make `CheckAsync` the cheapest authenticated request,** with no prompt and no tokens. A failure of the vendor is a result, not an exception.
7. **Keep no state across tenants.** Only the gateway's client cache calls your factory methods, once per tenant, connection, model and credential version.

## Registering it

```csharp
builder.Services.AddPrismGateway(builder.Configuration).AddModelProvider<EchoModelProvider>();
```

Name it in a connection: `Prism:Gateway:Connections:echo:Provider` = `echo`. A package usually offers its own `AddEcho()` extension that also registers a default connection with `AddDefaultConnection`.

## Proving it

Derive a test class from `ChatModelConformance` (and `EmbeddingModelConformance` or `RerankModelConformance` where they apply) in `PrismAI.Gateway.Conformance`.

- **The scripted endpoint.** The suite drives your provider against a `ConformanceEndpoint`, an `HttpMessageHandler` that answers in your vendor's wire format. You describe that format with a `ConformanceWire`.
- **What it checks:** mapping of every failure, `Retry-After`, no retries, cancellation, streaming, a stream cut off, usage in one form, and the cheapest check.

```csharp
public sealed class EchoChatConformance : ChatModelConformance
{
    protected override IChatModelProvider CreateProvider() => new EchoModelProvider();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new EchoWire()));
}
```

See `tests/Prism.Gateway.SampleTests/ThirdPartyProviderSampleTests.cs` for the full example.
