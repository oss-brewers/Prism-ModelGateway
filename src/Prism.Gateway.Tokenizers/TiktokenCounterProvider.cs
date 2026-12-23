using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.ML.Tokenizers;

namespace Prism.Gateway.Tokenizers;

/// <summary>Exact counters for the tokenizer identifiers that <c>Microsoft.ML.Tokenizers</c> supplies (design 03, section 8). The count of text is exact;
/// the framing of messages stays approximate, since providers do not publish it.</summary>
public sealed class TiktokenCounterProvider : ITokenCounterProvider
{
    /// <summary>The identifiers this provider counts for.</summary>
    public static IReadOnlyList<string> Identifiers { get; } = ["o200k_base", "cl100k_base"];

    private readonly ConcurrentDictionary<string, ITokenCounter> _counters = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ITokenCounter? GetCounter(string tokenizerId) =>
        Identifiers.Contains(tokenizerId, StringComparer.Ordinal)
            ? _counters.GetOrAdd(tokenizerId, id => new TiktokenCounter(TiktokenTokenizer.CreateForEncoding(id)))
            : null;

    private sealed class TiktokenCounter(Tokenizer tokenizer) : ITokenCounter
    {
        private const int TokensPerMessage = 4;

        public bool IsApproximate => false;

        public int Count(string text) => string.IsNullOrEmpty(text) ? 0 : tokenizer.CountTokens(text);

        public int Count(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(messages);
            var total = 0;
            foreach (var message in messages)
            {
                total += TokensPerMessage + Count(message.Text);
                foreach (var call in message.Contents.OfType<FunctionCallContent>())
                {
                    total += Count(call.Name) + Count(JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions));
                }
            }

            if (options is not null)
            {
                total += Count(options.Instructions ?? string.Empty);
                foreach (var tool in options.Tools ?? [])
                {
                    total += tool is AIFunctionDeclaration f ? Count(f.Name) + Count(f.Description) + Count(f.JsonSchema.GetRawText()) : Count(tool.Name);
                }
            }

            return total;
        }
    }
}

/// <summary>Registers the exact counters.</summary>
public static class TokenizersGatewayBuilderExtensions
{
    /// <summary>Adds exact token counters for <c>o200k_base</c> and <c>cl100k_base</c>; the catalogue uses them for a descriptor that names one.</summary>
    /// <param name="builder">The gateway's builder.</param>
    /// <returns>The builder.</returns>
    public static PrismGatewayBuilder AddTokenizers(this PrismGatewayBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITokenCounterProvider, TiktokenCounterProvider>());
        return builder;
    }
}
