using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Prism.Gateway.Tokens;

/// <summary>One token for every four characters of text, rounded up, plus four tokens for each message and the serialised
/// length of each tool declaration by the same rule (design 03, section 8). Needs no data file.</summary>
public sealed class ApproximateTokenCounter : ITokenCounter
{
    /// <summary>The shared instance.</summary>
    public static ApproximateTokenCounter Instance { get; } = new();

    /// <summary>Tokens added for each message.</summary>
    public const int TokensPerMessage = 4;

    /// <inheritdoc />
    public bool IsApproximate => true;

    /// <inheritdoc />
    public int Count(string text) => string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;

    /// <inheritdoc />
    public int Count(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var total = 0;
        foreach (var message in messages)
        {
            total += TokensPerMessage;
            foreach (var content in message.Contents)
            {
                total += content switch
                {
                    TextContent text => Count(text.Text),
                    TextReasoningContent reasoning => Count(reasoning.Text),
                    FunctionCallContent call => Count(call.Name) + Count(call.Arguments is null ? string.Empty : JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions)),
                    FunctionResultContent result => Count(result.Result?.ToString() ?? string.Empty),
                    _ => 0,
                };
            }
        }

        if (options is not null)
        {
            total += Count(options.Instructions ?? string.Empty);
            foreach (var tool in options.Tools ?? [])
            {
                total += tool is AIFunctionDeclaration function
                    ? Count(function.Name) + Count(function.Description) + Count(function.JsonSchema.GetRawText())
                    : Count(tool.Name);
            }
        }

        return total;
    }
}

/// <summary>Finds the counter of a tokenizer: a host's or the tokenizers package's exact counter, otherwise the approximate one.</summary>
internal sealed class TokenCounterRegistry(IEnumerable<ITokenCounterProvider> providers)
{
    private readonly ITokenCounterProvider[] _providers = providers.Reverse().ToArray();

    public ITokenCounter Get(string? tokenizerId)
    {
        if (tokenizerId is null)
        {
            return ApproximateTokenCounter.Instance;
        }

        foreach (var provider in _providers)
        {
            if (provider.GetCounter(tokenizerId) is { } counter)
            {
                return counter;
            }
        }

        return ApproximateTokenCounter.Instance;
    }
}
