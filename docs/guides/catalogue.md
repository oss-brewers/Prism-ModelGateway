# The catalogue

Requirements: section 7.3, `GW-CAT-*`. Design 03.

The catalogue says what each model is. It is built in layers, and a later layer corrects an earlier one, field by field:

1. **The provider package's shipped table** of the vendor's published models (`IModelProvider.DescribeKnownModels`).
2. **The provider's own answer** for a model it is asked about (`DescribeAsync`), where the API offers one.
3. **The operator's corrections**, under `Prism:Gateway:Catalogue:<connection>/<model>`.

A model that no layer describes is **unknown** and is refused with `model.unknown`. The gateway never assumes a model can do something.

## A descriptor

| Field | Meaning |
|---|---|
| `Kind` | `Chat`, `Embedding` or `Rerank` |
| `Capabilities` | `Streaming`, `Tools`, `ParallelToolCalls`, `StructuredOutput`, `ImageInput`, `FileInput`, `Reasoning`, `PromptCaching` |
| `ContextWindow`, `MaxOutputTokens` | In tokens |
| `EmbeddingDimensions`, `ShortenedDimensions` | For an embedding model |
| `TokenizerId` | The counter for token estimates. Exact counters for `o200k_base` and `cl100k_base` come with `AddTokenizers()` |
| `Parameters` | Default parameters for the model; a call's own options win |

## Describing a model the package does not know

An OpenAI-compatible endpoint, a fine-tune or a new release needs a correction:

```json
"Catalogue": {
  "local/qwen2.5-coder": { "Kind": "Chat", "Capabilities": [ "Streaming", "Tools" ], "ContextWindow": 32768, "TokenizerId": "cl100k_base" },
  "openai/text-embedding-3-large": { "ShortenedDimensions": [ 256, 1024 ] }
}
```

Catalogue corrections, routes, defaults and prices are read again when configuration changes, without a restart.

## Capabilities and quirks

- **The capability check.** `ModelRequest.Requires` is checked against the descriptor before the call. A model without the capability is refused with `model.capability_missing`, and nothing is sent.
- **Quirks.** For an OpenAI-compatible endpoint, `Quirks:NoTools` and `Quirks:NoJsonSchema` remove the matching capabilities from every model of the connection.
- **Missing stream usage.** With `Quirks:NoUsageInStream`, the usage of a streamed call is recorded as unknown, never as zero.

## Listing models

`IModelCatalogue.ListModelsAsync(tenant, connection, ct)` asks the connection's own endpoint which models it serves, then describes each one. `prism-gateway models list <connection> --tenant <id>` does the same from the command line. Over HTTP, `GET /v1/models` lists the configured and default connections' models that the caller's tenant may use.

## Routes and defaults

A **route** is a named, ordered list of model references.

```json
"Routes":   { "summarise": [ "anthropic/claude-sonnet-5-5", "openai/gpt-4o" ] },
"Defaults": { "Chat": "summarise", "Embedding": "openai/text-embedding-3-small" }
```

A tenant's settings can define routes and defaults of their own, within the models the deployment permits it. The tenant's win.
