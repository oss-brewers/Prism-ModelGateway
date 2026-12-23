using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Prism.Gateway.Testing;

/// <summary>One answer of a <see cref="ScriptedChatClient"/>: text, tool calls, usage, a finish reason, a delay or a failure, whole or streamed.</summary>
public sealed record ScriptedResponse
{
    /// <summary>The answer's text.</summary>
    public string? Text { get; init; }

    /// <summary>Reasoning content, delivered as reasoning.</summary>
    public string? Reasoning { get; init; }

    /// <summary>Tool calls the model makes.</summary>
    public IReadOnlyList<FunctionCallContent> ToolCalls { get; init; } = [];

    /// <summary>The usage reported; null for a provider that reports none.</summary>
    public UsageDetails? Usage { get; init; } = new() { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 };

    /// <summary>The finish reason of the last update.</summary>
    public ChatFinishReason? FinishReason { get; init; } = ChatFinishReason.Stop;

    /// <summary>A delay before the answer, on the client's clock.</summary>
    public TimeSpan Delay { get; init; }

    /// <summary>A delay between streamed updates, on the client's clock.</summary>
    public TimeSpan UpdateDelay { get; init; }

    /// <summary>Thrown instead of answering.</summary>
    public Exception? Failure { get; init; }

    /// <summary>Characters in each streamed text update.</summary>
    public int ChunkSize { get; init; } = 4;

    /// <summary>A stream that ends quietly after this many updates, without a finish reason.</summary>
    public int? BreakAfterUpdates { get; init; }

    /// <summary>A stream that throws this after <see cref="FailAfterUpdates"/> updates.</summary>
    public Exception? StreamFailure { get; init; }

    /// <summary>The number of updates before <see cref="StreamFailure"/>.</summary>
    public int FailAfterUpdates { get; init; }

    /// <summary>The model named in the response.</summary>
    public string? ModelId { get; init; }

    /// <summary>When true, the answer is never used up.</summary>
    public bool Repeat { get; init; }

    /// <summary>A text answer.</summary>
    /// <param name="text">The text.</param>
    /// <param name="inputTokens">Reported input tokens.</param>
    /// <param name="outputTokens">Reported output tokens.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse WithText(string text, long inputTokens = 10, long outputTokens = 5) => new()
    {
        Text = text,
        Usage = new UsageDetails { InputTokenCount = inputTokens, OutputTokenCount = outputTokens, TotalTokenCount = inputTokens + outputTokens },
    };

    /// <summary>A failure.</summary>
    /// <param name="failure">The exception to throw.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse Failing(Exception failure) => new() { Failure = failure, Usage = null };

    /// <summary>A tool call.</summary>
    /// <param name="name">The tool.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="callId">The call's identifier.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse WithToolCall(string name, IDictionary<string, object?>? arguments = null, string? callId = null) => new()
    {
        ToolCalls = [new FunctionCallContent(callId ?? $"call_{name}", name, arguments ?? new Dictionary<string, object?>())],
        FinishReason = ChatFinishReason.ToolCalls,
    };
}

/// <summary>A request a <see cref="ScriptedChatClient"/> received.</summary>
/// <param name="Messages">A copy of the messages.</param>
/// <param name="Options">A copy of the options.</param>
/// <param name="Streaming">Whether it was a streamed call.</param>
public sealed record ScriptedRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, bool Streaming)
{
    /// <summary>The text of the last user message.</summary>
    public string LastUserText => Messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
}

/// <summary>Thrown when a script runs out: the test meets a request it did not expect.</summary>
public sealed class ScriptExhaustedException(string message) : InvalidOperationException(message);

/// <summary>An <see cref="IChatClient"/> that answers from a script, whole or streamed, and records the requests it received (GW-TST-1).
/// A script that runs out fails the test with the unexpected request.</summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly ConcurrentQueue<ScriptedResponse> _script = new();
    private readonly ConcurrentQueue<ScriptedRequest> _requests = new();
    private int _calls;

    /// <summary>Creates a client.</summary>
    /// <param name="script">The answers, in order.</param>
    public ScriptedChatClient(params ScriptedResponse[] script)
        : this(TimeProvider.System, script)
    {
    }

    /// <summary>Creates a client on a clock.</summary>
    /// <param name="time">The clock of delays.</param>
    /// <param name="script">The answers, in order.</param>
    public ScriptedChatClient(TimeProvider time, params ScriptedResponse[] script)
    {
        Time = time ?? TimeProvider.System;
        foreach (var response in script ?? [])
        {
            _script.Enqueue(response);
        }
    }

    /// <summary>The model named in responses.</summary>
    public string ModelId { get; set; } = "scripted-model";

    /// <summary>The clock of delays. The test host sets its fake clock.</summary>
    public TimeProvider Time { get; set; }

    /// <summary>The requests received, in order.</summary>
    public IReadOnlyList<ScriptedRequest> Requests => _requests.ToList();

    /// <summary>The number of calls that reached this client.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The number of answers left.</summary>
    public int Remaining => _script.Count;

    /// <summary>Whether <see cref="Dispose"/> was called.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>Adds answers to the script.</summary>
    /// <param name="responses">The answers.</param>
    /// <returns>This client.</returns>
    public ScriptedChatClient Enqueue(params ScriptedResponse[] responses)
    {
        foreach (var response in responses ?? [])
        {
            _script.Enqueue(response);
        }

        return this;
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = Next(messages, options, streaming: false);
        if (response.Delay > TimeSpan.Zero)
        {
            await Task.Delay(response.Delay, Time, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (response.Failure is not null)
        {
            throw response.Failure;
        }

        var message = new ChatMessage(ChatRole.Assistant, Contents(response));
        return new ChatResponse(message)
        {
            ModelId = response.ModelId ?? ModelId,
            FinishReason = response.FinishReason,
            Usage = response.Usage,
            ResponseId = $"resp_{Calls}",
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = Next(messages, options, streaming: true);
        if (response.Delay > TimeSpan.Zero)
        {
            await Task.Delay(response.Delay, Time, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (response.Failure is not null)
        {
            throw response.Failure;
        }

        var updates = Updates(response).ToList();
        for (var i = 0; i < updates.Count; i++)
        {
            if (response.StreamFailure is not null && i == response.FailAfterUpdates)
            {
                throw response.StreamFailure;
            }

            if (response.BreakAfterUpdates is { } breakAfter && i == breakAfter)
            {
                yield break;
            }

            if (i > 0 && response.UpdateDelay > TimeSpan.Zero)
            {
                await Task.Delay(response.UpdateDelay, Time, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            yield return updates[i];
        }

        if (response.StreamFailure is not null && response.FailAfterUpdates >= updates.Count)
        {
            throw response.StreamFailure;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, ModelId)
        : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose() => IsDisposed = true;

    private ScriptedResponse Next(IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        var list = messages.Select(m => m.Clone()).ToList();
        _requests.Enqueue(new ScriptedRequest(list, options?.Clone(), streaming));
        Interlocked.Increment(ref _calls);
        while (_script.TryPeek(out var head))
        {
            if (head.Repeat)
            {
                return head;
            }

            if (_script.TryDequeue(out var taken))
            {
                return taken;
            }
        }

        var text = list.LastOrDefault()?.Text ?? string.Empty;
        throw new ScriptExhaustedException(
            $"The script of the model '{ModelId}' ran out. Unexpected {(streaming ? "streamed " : string.Empty)}request #{Calls} with {list.Count} message(s); last: \"{(text.Length > 200 ? text[..200] + "…" : text)}\".");
    }

    private static List<AIContent> Contents(ScriptedResponse response)
    {
        var contents = new List<AIContent>();
        if (response.Reasoning is not null)
        {
            contents.Add(new TextReasoningContent(response.Reasoning));
        }

        if (response.Text is not null)
        {
            contents.Add(new TextContent(response.Text));
        }

        contents.AddRange(response.ToolCalls);
        return contents;
    }

    private IEnumerable<ChatResponseUpdate> Updates(ScriptedResponse response)
    {
        var id = $"resp_{Calls}";
        if (response.Reasoning is not null)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(response.Reasoning)]) { ResponseId = id, MessageId = id, ModelId = response.ModelId ?? ModelId };
        }

        var text = response.Text ?? string.Empty;
        var size = Math.Max(1, response.ChunkSize);
        for (var i = 0; i < text.Length; i += size)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i, Math.Min(size, text.Length - i))) { ResponseId = id, MessageId = id, ModelId = response.ModelId ?? ModelId };
        }

        foreach (var call in response.ToolCalls)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [call]) { ResponseId = id, MessageId = id, ModelId = response.ModelId ?? ModelId };
        }

        var last = new ChatResponseUpdate { ResponseId = id, MessageId = id, FinishReason = response.FinishReason, ModelId = response.ModelId ?? ModelId };
        if (response.Usage is not null)
        {
            last.Contents = [new UsageContent(response.Usage)];
        }

        yield return last;
    }
}

/// <summary>A deterministic embedding generator: the vector is derived from a hash of the text, with the dimensions asked for, and is of unit
/// length. Equal texts give equal vectors, so a test needs no model (GW-TST-1).</summary>
public sealed class HashEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private int _calls;

    /// <summary>Creates a generator.</summary>
    /// <param name="dimensions">The dimensions when a call asks for none.</param>
    public HashEmbeddingGenerator(int dimensions = 384) => Dimensions = dimensions;

    /// <summary>The default dimensions.</summary>
    public int Dimensions { get; }

    /// <summary>The number of requests received.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The batch sizes received, in order.</summary>
    public ConcurrentQueue<int> BatchSizes { get; } = new();

    /// <summary>Thrown by the next call, then cleared.</summary>
    public Exception? FailNext { get; set; }

    /// <inheritdoc />
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _calls);
        if (FailNext is { } failure)
        {
            FailNext = null;
            throw failure;
        }

        var inputs = values.ToList();
        BatchSizes.Enqueue(inputs.Count);
        var dimensions = options?.Dimensions ?? Dimensions;
        var result = new GeneratedEmbeddings<Embedding<float>>(inputs.Select(text => new Embedding<float>(Vector(text, dimensions)) { ModelId = "hash" }))
        {
            Usage = new UsageDetails { InputTokenCount = inputs.Sum(t => (long)Math.Max(1, (t.Length + 3) / 4)) },
        };
        result.Usage.TotalTokenCount = result.Usage.InputTokenCount;
        return Task.FromResult(result);
    }

    /// <summary>The vector of a text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="dimensions">The dimensions.</param>
    /// <returns>A unit vector.</returns>
    public static float[] Vector(string text, int dimensions)
    {
        ArgumentNullException.ThrowIfNull(text);
        var seed = BitConverter.ToInt32(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)), 0);
#pragma warning disable CA5394 // Deterministic test vectors, not security.
        var random = new Random(seed);
        var vector = new float[dimensions];
        double norm = 0;
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] = (float)(random.NextDouble() * 2 - 1);
            norm += vector[i] * vector[i];
        }
#pragma warning restore CA5394
        var length = (float)Math.Sqrt(norm);
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] /= length;
        }

        return vector;
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("scripted", null, "hash", Dimensions)
        : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}

/// <summary>Scores documents from a script, or by the words a document shares with the query (GW-TST-3).</summary>
public sealed class ScriptedReranker : IReranker
{
    private readonly ConcurrentQueue<IReadOnlyList<double>> _scores = new();
    private int _calls;

    /// <summary>Creates a reranker with scripted scores, one list for each call, in document order.</summary>
    /// <param name="scores">The scores of each call.</param>
    public ScriptedReranker(params IReadOnlyList<double>[] scores)
    {
        foreach (var call in scores ?? [])
        {
            _scores.Enqueue(call);
        }
    }

    /// <summary>The number of calls received.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Thrown by every call while set.</summary>
    public Exception? Failure { get; set; }

    /// <inheritdoc />
    public ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(documents);
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _calls);
        if (Failure is not null)
        {
            throw Failure;
        }

        var scores = _scores.TryDequeue(out var scripted) ? scripted : documents.Select(d => Overlap(query, d)).ToList();
        var results = scores.Select((s, i) => new RerankResult(i, s)).OrderByDescending(r => r.Score).ThenBy(r => r.Index).ToList();
        if (topN is { } n)
        {
            results = results.Take(n).ToList();
        }

        return ValueTask.FromResult(new RerankResponse
        {
            Results = results,
            ModelId = "scripted-rerank",
            Usage = new UsageDetails { InputTokenCount = documents.Sum(d => (long)((d.Length + 3) / 4)) },
        });
    }

    private static double Overlap(string query, string document)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToUpperInvariant()).ToHashSet();
        var docWords = document.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToUpperInvariant()).ToList();
        return docWords.Count == 0 ? 0 : docWords.Count(words.Contains) / (double)docWords.Count;
    }
}

/// <summary>Helpers for scripted tool calls.</summary>
public static class ScriptedJson
{
    /// <summary>Arguments from an anonymous object.</summary>
    /// <param name="value">The object.</param>
    /// <returns>The arguments.</returns>
    public static Dictionary<string, object?> Arguments(object value) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(value)) ?? [];
}
