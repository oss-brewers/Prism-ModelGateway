# Writing a provider

A third party adds a model provider without changing the gateway (GW-PRV-2). This sample is a provider for "Echo", a fictitious HTTP API.

1. **Implement `IChatModelProvider`** (and `IEmbeddingModelProvider` or `IRerankModelProvider` where the API offers them). `CreateChatClient` returns an `IChatClient`.
2. **Follow the obligations of design 03, section 1:**
   - Send every request through `ConnectionContext.Transport` (use `ProviderHttp.CreateClient`).
   - Do not retry, and set no timeout of your own: the gateway does both.
   - Map every failure with a `ProviderErrorMap`, so that only the gateway's first seven exceptions leave the package.
   - Report usage in one form: cache counts are part of the input, reasoning is part of the output.
   - Raise `ModelResponseException` for a stream cut off after its first update.
3. **Register it** with `builder.Services.AddPrismGateway().AddModelProvider<EchoModelProvider>()`, and name it in a connection's `Provider`.
4. **Prove it with the conformance suite:** derive one class from `ChatModelConformance` (package `PrismAI.Gateway.Conformance`). It runs the suite against a scripted endpoint that you describe with a `ConformanceWire`. See `tests/Prism.Gateway.SampleTests/ThirdPartyProviderSampleTests.cs`.

Against published packages, replace the project reference with `<PackageReference Include="PrismAI.Gateway.Abstractions" />`.
