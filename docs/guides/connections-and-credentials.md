# Connections and credentials

Requirements: section 7.2, `GW-PRV-*`. Design 03 and design 06 §6.

A **connection** is a provider with an endpoint, a credential and settings. Its name is the first half of a model reference: `openai/gpt-4o` is model `gpt-4o` on connection `openai`.

## Where connections come from

A name is looked up in this order, and the first match wins:

1. **The tenant's settings.** A connection of the tenant's own, or an *overlay*: an entry with no `Provider`, which gives the deployment's connection of that name the tenant's own credential.
2. **The host's `IConnectionSource`**, if one is registered (`UseConnectionSource<T>()`). A product can keep connections in its own store this way. Each answer is cached for `Tenancy:SettingsCacheExpiry`. A call to it has 2 s, and a failure refuses the call.
3. **The deployment's configuration**, under `Prism:Gateway:Connections:<name>`.
4. **A default connection**, registered by `AddAnthropic()`, `AddOpenAI()`, `AddOllama()` or `AddOpenAICompatible(name)`. It uses the provider's default endpoint, if it has one, and the secret of the same name. `AddOpenAICompatible` has no default endpoint, so its connection's `Endpoint` must be in configuration.

A connection in configuration that names no `Provider` takes the provider of a default connection of the same name, and otherwise the provider whose identifier is its name.

```json
"Prism": { "Gateway": {
  "Connections": {
    "openai":   { "Credential": "openai-prod" },
    "azure-eu": { "Provider": "openai-compatible", "Endpoint": "https://eu.models.example/v1/", "Credential": "azure-eu-key" },
    "ollama":   { "AllowInsecureTransport": true, "Settings": { "KeepAlive": "10m" } }
  }
} }
```

| Key | Default | Meaning |
|---|---|---|
| `Provider` | a default connection's provider of the same name, else the connection's name | `anthropic`, `openai`, `openai-compatible`, `ollama`, or a third party's id |
| `Endpoint` | the provider's | The base address. Must be `https` unless `AllowInsecureTransport` is true |
| `Credential` | the connection's name | The name of a secret, never a value |
| `Settings` | — | The provider's own settings, listed below |
| `Parameters` | — | Default `Temperature`, `TopP`, `MaxOutputTokens`, `StopSequences`, `Seed`, `ReasoningEffort`, `Additional`. A call's own options win |
| `Retry`, `EmbeddingBatch` | the deployment's | Per-connection overrides |

Provider settings:

| Provider | Settings |
|---|---|
| Anthropic | `Version` (the `anthropic-version` header), `Beta` (comma-separated beta flags) |
| OpenAI and OpenAI-compatible | `Organization`, `Project`; for compatible endpoints `Quirks:NoTools`, `Quirks:NoJsonSchema`, `Quirks:NoUsageInStream`, `Quirks:ReasoningTag` |
| Ollama | `KeepAlive`, `NumCtx` |

The full key list is in [configuration](../reference/configuration.md). An unknown setting, a missing required one, an `http` endpoint without consent or an unknown provider stops start-up with a message that names the key and the fix.

## Credentials

The gateway asks the registered `ISecretProvider` for a credential when it builds a client:

```csharp
ValueTask<SecretValue> GetAsync(SecretReference reference, string? tenant, CancellationToken ct);
```

- **The default provider** reads configuration: `Prism:Gateway:Secrets:<name>` for the deployment, and `Prism:Gateway:Secrets:Tenants:<tenant>:<name>` for a tenant. Environment variables and a key vault configuration provider work as they do for any .NET configuration.
- **Your own provider:** register a key vault or similar with `UseSecretProvider<T>()`.
- **Scope.** A tenant's reference is resolved in the tenant's scope only: it cannot name a secret of the deployment or of another tenant. The default provider matches the tenant's section exactly, case included, as tenant ids are compared, so tenant `ACME` does not read the secrets of tenant `acme`. A provider of your own must scope references the same way; derive a test from `SecretProviderConformance` (package `PrismAI.Gateway.Conformance`) to prove it.
- **Handling.** `SecretValue` prints and serialises as a mask. No log, span, usage record, audit record or exception carries a credential.
- **Lifetime.** A credential is kept at most `Secrets:MaxAge` (5 min). When the provider refuses it, the client is dropped at once.
- **Failure.** A read has `Secrets:ReadTimeout` (5 s). If it fails, no client is built and the call is refused with `gateway.unavailable`. A provider that requires a credential is never called without it. For a provider whose credential is optional, such as Ollama, a reference that names no secret leaves the call without a credential.

Rotation is described in [operations](../operations.md#rotating-a-credential).

## Checking a connection

`IGatewayAdministration.CheckConnectionAsync(caller, tenant, name, ct)` checks a connection as the given tenant, with its credential, transport and guard. So do `prism-gateway connections check <name> --tenant <id>` and `POST /manage/tenants/{tenant}/connections/{name}/check`. The check:

- Makes the cheapest authenticated request: no prompt, no tokens.
- Has 10 s and does not retry.
- Is cached for 60 s.
- Needs `gateway.connections.check`, and is audited.

## A tenant's own connections

Tenants can have connections of their own while `Tenancy:AllowTenantConnections` is true (the default). The rules:

- **The guard.** A tenant's endpoint must pass the host's `IEndpointGuard`, both when the settings are written and each time a connection is opened. With no guard registered, every tenant endpoint is refused. See [security](security.md).
- **Plain HTTP** needs both the tenant's `AllowInsecureTransport` and the deployment's `Tenancy:AllowTenantInsecureTransport`.
