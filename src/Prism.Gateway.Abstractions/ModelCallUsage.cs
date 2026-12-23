using Microsoft.Extensions.AI;

namespace Prism.Gateway;

/// <summary>What a call cost and which model answered, attached to the response (GW-API-9).</summary>
public sealed record ModelCallUsage
{
    /// <summary>The model that answered.</summary>
    public required ModelRef Model { get; init; }

    /// <summary>The models that were tried before it.</summary>
    public IReadOnlyList<ModelRef> FailedOver { get; init; } = [];

    /// <summary>The attempts sent to the model that answered.</summary>
    public required int Attempts { get; init; }

    /// <summary>Every input token, the cache counts included.</summary>
    public long InputTokens { get; init; }

    /// <summary>Every output token, reasoning included.</summary>
    public long OutputTokens { get; init; }

    /// <summary>The part of the input read from the provider's cache.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>The part of the input written to the provider's cache.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>The part of the output that was reasoning.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>Null when the model has no price (GW-USE-2).</summary>
    public decimal? Cost { get; init; }

    /// <summary>The currency of <see cref="Cost"/>.</summary>
    public string? Currency { get; init; }

    /// <summary>The version of the price table in effect.</summary>
    public string? PriceVersion { get; init; }

    /// <summary>Whether the provider reported token counts. False means the counts are unknown, not zero.</summary>
    public bool TokensReported { get; init; } = true;

    /// <summary>From the start of the call to its end, backoff included.</summary>
    public required TimeSpan Duration { get; init; }
}

/// <summary>Keys the gateway uses in <see cref="AdditionalPropertiesDictionary"/> and <see cref="UsageDetails.AdditionalCounts"/>.</summary>
public static class GatewayKeys
{
    /// <summary>The <see cref="ModelCallUsage"/> of a response, an update or generated embeddings.</summary>
    public const string Usage = "prism.gateway.usage";

    /// <summary>The cache-write count in <see cref="UsageDetails.AdditionalCounts"/>, filled by a provider package.</summary>
    public const string CacheWriteTokens = "prism.gateway.cache_write_tokens";

    /// <summary>A caller's prompt-caching hint in <see cref="ChatOptions.AdditionalProperties"/>; a call that sets it needs <see cref="ModelCapabilities.PromptCaching"/>.</summary>
    public const string PromptCacheHint = "prism.gateway.prompt_cache";
}

/// <summary>Reads the gateway's usage from what a call returned.</summary>
public static class GatewayUsageExtensions
{
    /// <summary>The usage of a whole or assembled response.</summary>
    /// <param name="response">The response.</param>
    /// <returns>The usage, or null when the response did not come through the gateway.</returns>
    public static ModelCallUsage? GetGatewayUsage(this ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return Read(response.AdditionalProperties);
    }

    /// <summary>The usage carried by an update. Only the last update of a stream carries it.</summary>
    /// <param name="update">The update.</param>
    /// <returns>The usage, or null.</returns>
    public static ModelCallUsage? GetGatewayUsage(this ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return Read(update.AdditionalProperties);
    }

    /// <summary>The usage of generated embeddings.</summary>
    /// <param name="embeddings">The result.</param>
    /// <returns>The usage, or null.</returns>
    public static ModelCallUsage? GetGatewayUsage(this GeneratedEmbeddings<Embedding<float>> embeddings)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        return Read(embeddings.AdditionalProperties);
    }

    private static ModelCallUsage? Read(AdditionalPropertiesDictionary? properties) =>
        properties is not null && properties.TryGetValue(GatewayKeys.Usage, out var value) ? value as ModelCallUsage : null;
}
