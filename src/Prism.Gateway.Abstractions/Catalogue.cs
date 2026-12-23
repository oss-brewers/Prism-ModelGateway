using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Prism.Gateway;

/// <summary>What the gateway knows about models (design 01, section 4; design 03, section 5).</summary>
public interface IModelCatalogue
{
    /// <summary>The merged descriptor of a model the tenant may use.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="model">The model.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The descriptor.</returns>
    /// <exception cref="ModelUnknownException">No source describes the model, or the tenant may not use it.</exception>
    ValueTask<ModelDescriptor> DescribeAsync(string tenant, ModelRef model, CancellationToken ct);

    /// <summary>The models of a connection that the tenant may use.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="connection">The connection's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The descriptors.</returns>
    ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct);

    /// <summary>Steps 2 to 4 of resolution, without building a client. Throws what a request for a client would throw.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="target">The target.</param>
    /// <param name="fallbacks">The request's fallbacks.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The route, the target first.</returns>
    ValueTask<ResolvedRoute> ResolveAsync(string tenant, ModelTarget target, IReadOnlyList<ModelRef> fallbacks, CancellationToken ct);

    /// <summary>The exact counter for the model's tokenizer where one is registered, otherwise the approximate one.</summary>
    /// <param name="model">The model.</param>
    /// <returns>A counter.</returns>
    ITokenCounter GetTokenCounter(ModelDescriptor model);

    /// <summary>The cost at the price table in effect, or null when the model has no price.</summary>
    /// <param name="model">The model.</param>
    /// <param name="inputTokens">Input tokens.</param>
    /// <param name="outputTokens">Output tokens.</param>
    /// <returns>The cost, or null.</returns>
    decimal? EstimateCost(ModelDescriptor model, long inputTokens, long outputTokens);
}

/// <summary>What a model can do.</summary>
[Flags]
public enum ModelCapabilities
{
    /// <summary>Nothing beyond a whole response.</summary>
    None = 0,

    /// <summary>A streamed response.</summary>
    Streaming = 1,

    /// <summary>Tool calls.</summary>
    Tools = 2,

    /// <summary>Several tool calls in one response.</summary>
    ParallelToolCalls = 4,

    /// <summary>Output that follows a JSON schema.</summary>
    StructuredOutput = 8,

    /// <summary>Images as input.</summary>
    ImageInput = 16,

    /// <summary>Other files as input.</summary>
    FileInput = 32,

    /// <summary>Reasoning, with an effort.</summary>
    Reasoning = 64,

    /// <summary>The provider caches prompt prefixes.</summary>
    PromptCaching = 128,
}

/// <summary>A model's descriptor (GW-CAT-1).</summary>
/// <param name="Reference">The model.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="Capabilities">What it can do.</param>
/// <param name="ContextWindow">Its context window, in tokens.</param>
/// <param name="MaxOutputTokens">Its output limit, in tokens.</param>
/// <param name="EmbeddingDimensions">The dimensions of its embeddings.</param>
/// <param name="TokenizerId">The tokenizer that the catalogue looks up.</param>
public sealed record ModelDescriptor(ModelRef Reference, ModelKind Kind, ModelCapabilities Capabilities,
    int? ContextWindow = null, int? MaxOutputTokens = null, int? EmbeddingDimensions = null, string? TokenizerId = null)
{
    /// <summary>Sizes an embedding model can shorten its vectors to, beside <see cref="EmbeddingDimensions"/>.</summary>
    public IReadOnlyList<int> ShortenedDimensions { get; init; } = [];

    /// <summary>Whether the model declares every capability given.</summary>
    /// <param name="required">The capabilities.</param>
    /// <returns>True when none is missing.</returns>
    public bool Has(ModelCapabilities required) => (Capabilities & required) == required;
}

/// <summary>A resolved route: the target first, then the fallbacks.</summary>
/// <param name="Models">The models, in the order they are tried.</param>
public sealed record ResolvedRoute(IReadOnlyList<ModelDescriptor> Models);

/// <summary>Counts tokens for a model (design 03, section 8).</summary>
public interface ITokenCounter
{
    /// <summary>Whether the count is an estimate.</summary>
    bool IsApproximate { get; }

    /// <summary>The tokens of a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The count.</returns>
    int Count(string text);

    /// <summary>The tokens of messages, tool declarations and instructions.</summary>
    /// <param name="messages">The messages.</param>
    /// <param name="options">The options, whose tools and instructions count.</param>
    /// <returns>The count.</returns>
    int Count(IEnumerable<ChatMessage> messages, ChatOptions? options = null);
}

/// <summary>Supplies exact token counters by tokenizer identifier. The tokenizers package registers one; a host can register its own.</summary>
public interface ITokenCounterProvider
{
    /// <summary>The counter for a tokenizer, or null when this provider has none.</summary>
    /// <param name="tokenizerId">The descriptor's tokenizer identifier.</param>
    /// <returns>A counter, or null.</returns>
    ITokenCounter? GetCounter(string tokenizerId);
}

/// <summary>Reranks documents for a query. <c>Microsoft.Extensions.AI</c> has no such interface (design 02, section 10).</summary>
public interface IReranker
{
    /// <summary>Scores the documents against the query.</summary>
    /// <param name="query">The query.</param>
    /// <param name="documents">The documents.</param>
    /// <param name="topN">At most this many results; null for every document.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Results, best first.</returns>
    ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct);
}

/// <summary>A reranker's answer.</summary>
public sealed record RerankResponse
{
    /// <summary>Best first; at most topN of them.</summary>
    public required IReadOnlyList<RerankResult> Results { get; init; }

    /// <summary>The provider's name for the model.</summary>
    public string? ModelId { get; init; }

    /// <summary>The usage as the provider reported it.</summary>
    public UsageDetails? Usage { get; init; }

    /// <summary>Set by the gateway; null from a provider.</summary>
    public ModelCallUsage? GatewayUsage { get; init; }
}

/// <summary>One scored document.</summary>
/// <param name="Index">The document's position in the request.</param>
/// <param name="Score">The provider's score, comparable only within one response.</param>
public readonly record struct RerankResult(int Index, double Score);

/// <summary>A default for the parameters of a call, for a connection or a model. Never the options of a call (design 02, section 4).</summary>
public sealed record ModelParameters
{
    /// <summary>Temperature.</summary>
    public float? Temperature { get; init; }

    /// <summary>Nucleus sampling.</summary>
    public float? TopP { get; init; }

    /// <summary>The output limit.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>Stop sequences. A caller's list replaces this one.</summary>
    public IReadOnlyList<string>? StopSequences { get; init; }

    /// <summary>A seed.</summary>
    public long? Seed { get; init; }

    /// <summary>A value of <see cref="ReasoningEffort"/>, by name.</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>Options that one provider alone reads, merged name by name into <see cref="ChatOptions.AdditionalProperties"/>.</summary>
    public IReadOnlyDictionary<string, JsonElement> Additional { get; init; } = new Dictionary<string, JsonElement>();
}

/// <summary>The retry policy of a model call (design 02, section 5).</summary>
public sealed record ModelRetryPolicy
{
    /// <summary>The policy with the design's defaults.</summary>
    public static ModelRetryPolicy Default { get; } = new();

    /// <summary>The first call and the retries, from 1 to 10.</summary>
    public int MaxAttempts { get; init; } = 4;

    /// <summary>The base of the exponential backoff.</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The largest computed delay.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The time allowed to one attempt.</summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>The time allowed to every attempt on one model, with the delays between them.</summary>
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(180);
}
