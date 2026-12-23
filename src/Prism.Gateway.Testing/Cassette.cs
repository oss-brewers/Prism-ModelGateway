using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Testing;

/// <summary>One recorded exchange: a request's messages and options, and the response or the updates of a stream.</summary>
public sealed record CassetteExchange
{
    /// <summary>The request in a readable, comparable form.</summary>
    public required string Request { get; init; }

    /// <summary>Whether the call was streamed.</summary>
    public bool Streaming { get; init; }

    /// <summary>The whole response, for a call that was not streamed.</summary>
    public ChatResponse? Response { get; init; }

    /// <summary>The updates, for a streamed call.</summary>
    public IReadOnlyList<ChatResponseUpdate>? Updates { get; init; }
}

/// <summary>A readable file of model exchanges, recorded once against a real provider and replayed in tests (GW-TST-2).</summary>
public sealed class Cassette
{
    private static readonly JsonSerializerOptions Json = new(AIJsonUtilities.DefaultOptions) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The exchanges, in the order they were recorded.</summary>
    public List<CassetteExchange> Exchanges { get; init; } = [];

    /// <summary>Recorded vectors, by text.</summary>
    public Dictionary<string, float[]> Embeddings { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The file form.</summary>
    /// <returns>Indented JSON.</returns>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads the file form.</summary>
    /// <param name="json">The JSON.</param>
    /// <returns>The cassette.</returns>
    public static Cassette FromJson(string json) => JsonSerializer.Deserialize<Cassette>(json, Json) ?? new Cassette();

    /// <summary>Writes the cassette to a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    public Task SaveAsync(string path, CancellationToken ct = default) => File.WriteAllTextAsync(path, ToJson(), ct);

    /// <summary>Reads a cassette from a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The cassette.</returns>
    public static async Task<Cassette> LoadAsync(string path, CancellationToken ct = default) => FromJson(await File.ReadAllTextAsync(path, ct));

    /// <summary>The readable, comparable form of a request: each message's role and text, then the options that change an answer.</summary>
    /// <param name="messages">The messages.</param>
    /// <param name="options">The options.</param>
    /// <returns>The form.</returns>
    public static string Describe(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            text.Append(message.Role.Value).Append(": ").Append(message.Text.ReplaceLineEndings(" ")).Append('\n');
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                text.Append("  tool-call ").Append(call.Name).Append('\n');
            }

            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                text.Append("  tool-result ").Append(result.CallId).Append('\n');
            }
        }

        if (options is not null)
        {
            if (options.Instructions is not null)
            {
                text.Append("instructions: ").Append(options.Instructions).Append('\n');
            }

            if (options.Tools is { Count: > 0 } tools)
            {
                text.Append("tools: ").Append(string.Join(",", tools.Select(t => t.Name))).Append('\n');
            }
        }

        return text.ToString();
    }
}

/// <summary>A request that a cassette does not hold. The message shows the difference from the nearest recorded request.</summary>
public sealed class CassetteMissException(string message) : InvalidOperationException(message);

/// <summary>Records the exchanges of a run. A cassette passes the redactor before it is written, and a known secret pattern stops the recording.</summary>
public sealed partial class RecordingChatClient : DelegatingChatClient
{
    private readonly Cassette _cassette;
    private readonly IRedactor? _redactor;

    /// <summary>Creates the client.</summary>
    /// <param name="inner">The real client.</param>
    /// <param name="cassette">Where exchanges go.</param>
    /// <param name="redactor">The redactor that recorded text passes, where one is registered.</param>
    public RecordingChatClient(IChatClient inner, Cassette cassette, IRedactor? redactor = null)
        : base(inner)
    {
        _cassette = cassette ?? throw new ArgumentNullException(nameof(cassette));
        _redactor = redactor;
    }

    /// <summary>Patterns of known secrets: provider API keys and bearer tokens.</summary>
    [GeneratedRegex(@"(sk-ant-[A-Za-z0-9_\-]{16,}|sk-(proj-)?[A-Za-z0-9_\-]{20,}|Bearer\s+[A-Za-z0-9\-._~+/]{20,}=*|AKIA[0-9A-Z]{16})")]
    public static partial Regex SecretPattern();

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var response = await base.GetResponseAsync(list, options, cancellationToken);
        Add(new CassetteExchange { Request = Redact(Cassette.Describe(list, options)), Response = RedactResponse(response) });
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
        {
            yield return update;
            updates.Add(update);
        }

        Add(new CassetteExchange
        {
            Request = Redact(Cassette.Describe(list, options)),
            Streaming = true,
            Updates = updates.Select(u => new ChatResponseUpdate(u.Role, u.Contents.Select(RedactContent).ToList())
            {
                FinishReason = u.FinishReason, ModelId = u.ModelId, ResponseId = u.ResponseId, MessageId = u.MessageId,
            }).ToList(),
        });
    }

    private void Add(CassetteExchange exchange)
    {
        var form = JsonSerializer.Serialize(exchange, AIJsonUtilities.DefaultOptions);
        if (SecretPattern().IsMatch(form))
        {
            throw new InvalidOperationException("The recording was stopped: an exchange holds what looks like a secret. Remove it from the prompt, or register a redactor.");
        }

        lock (_cassette)
        {
            _cassette.Exchanges.Add(exchange);
        }
    }

    private ChatResponse RedactResponse(ChatResponse response) =>
        new(response.Messages.Select(m => new ChatMessage(m.Role, m.Contents.Select(RedactContent).ToList())).ToList())
        {
            FinishReason = response.FinishReason, ModelId = response.ModelId, Usage = response.Usage, ResponseId = response.ResponseId,
        };

    private AIContent RedactContent(AIContent content) => content is TextContent text ? new TextContent(Redact(text.Text)) : content;

    private string Redact(string text) => _redactor is null ? text : _redactor.Redact(text, new RedactionContext(RedactionPurpose.Telemetry, null));
}

/// <summary>Replays a cassette by matching the request. A request that differs is a miss with a readable difference, never a silent pass.</summary>
public sealed class ReplayChatClient(Cassette cassette) : IChatClient
{
    private readonly HashSet<int> _used = [];

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var exchange = Find(messages, options, streaming: false);
        return Task.FromResult(exchange.Response ?? throw new CassetteMissException("The recorded exchange was streamed; the replayed call was not."));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var exchange = Find(messages, options, streaming: true);
        foreach (var update in exchange.Updates ?? throw new CassetteMissException("The recorded exchange was not streamed; the replayed call was."))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return update;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private CassetteExchange Find(IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        ArgumentNullException.ThrowIfNull(cassette);
        var request = Cassette.Describe(messages, options);
        lock (_used)
        {
            for (var i = 0; i < cassette.Exchanges.Count; i++)
            {
                var exchange = cassette.Exchanges[i];
                if (!_used.Contains(i) && exchange.Streaming == streaming && string.Equals(exchange.Request, request, StringComparison.Ordinal))
                {
                    _used.Add(i);
                    return exchange;
                }
            }
        }

        var nearest = cassette.Exchanges.OrderBy(e => Distance(e.Request, request)).FirstOrDefault();
        throw new CassetteMissException("The cassette holds no exchange for this request." + Environment.NewLine + Difference(nearest?.Request ?? string.Empty, request));
    }

    private static int Distance(string a, string b)
    {
        var aLines = a.Split('\n');
        var bLines = b.Split('\n');
        return aLines.Except(bLines).Count() + bLines.Except(aLines).Count();
    }

    /// <summary>A line-by-line difference: '-' recorded, '+' requested.</summary>
    internal static string Difference(string recorded, string requested)
    {
        var a = recorded.Split('\n');
        var b = requested.Split('\n');
        var text = new StringBuilder();
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : null;
            var y = i < b.Length ? b[i] : null;
            if (x == y)
            {
                continue;
            }

            if (x is not null)
            {
                text.Append("- ").AppendLine(x);
            }

            if (y is not null)
            {
                text.Append("+ ").AppendLine(y);
            }
        }

        return text.ToString();
    }
}

/// <summary>Replays recorded vectors by text.</summary>
public sealed class RecordedEmbeddingGenerator(Cassette cassette) : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <inheritdoc />
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cassette);
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            if (!cassette.Embeddings.TryGetValue(value, out var vector))
            {
                throw new CassetteMissException($"The cassette holds no vector for the text \"{(value.Length > 80 ? value[..80] + "…" : value)}\".");
            }

            result.Add(new Embedding<float>(vector));
        }

        result.Usage = new UsageDetails { InputTokenCount = result.Count };
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
