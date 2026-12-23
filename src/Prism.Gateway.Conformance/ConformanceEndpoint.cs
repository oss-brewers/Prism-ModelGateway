using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Conformance;

/// <summary>A failure the endpoint produces on demand: a status, an error type and a retry time.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="ErrorType">The provider's error type.</param>
/// <param name="RetryAfterSeconds">The <c>retry-after</c> header, in seconds.</param>
public sealed record ConformanceFailure(int Status, string? ErrorType = null, int? RetryAfterSeconds = null);

/// <summary>A request the endpoint received.</summary>
/// <param name="Method">The method.</param>
/// <param name="Path">The path.</param>
/// <param name="Body">The body, as text.</param>
/// <param name="Headers">The headers, by name.</param>
public sealed record ConformanceRequest(string Method, string Path, string Body, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>The body, parsed, or null.</summary>
    public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);
}

/// <summary>Renders scripted answers in one provider's wire protocol (design 10, section 7).</summary>
public abstract class ConformanceWire
{
    /// <summary>A whole or streamed chat answer.</summary>
    /// <param name="request">The request.</param>
    /// <param name="response">The scripted answer.</param>
    /// <returns>The HTTP response.</returns>
    public abstract HttpResponseMessage Chat(ConformanceRequest request, ScriptedResponse response);

    /// <summary>An embeddings answer, one vector for each input.</summary>
    /// <param name="request">The request.</param>
    /// <param name="vectors">The vectors.</param>
    /// <param name="inputTokens">Reported tokens.</param>
    /// <returns>The HTTP response.</returns>
    public virtual HttpResponseMessage Embeddings(ConformanceRequest request, IReadOnlyList<float[]> vectors, int inputTokens) =>
        throw new NotSupportedException("This wire has no embeddings.");

    /// <summary>The inputs of an embeddings request.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The texts.</returns>
    public virtual IReadOnlyList<string> EmbeddingInputs(ConformanceRequest request) => [];

    /// <summary>A failure.</summary>
    /// <param name="failure">The failure.</param>
    /// <returns>The HTTP response.</returns>
    public abstract HttpResponseMessage Failure(ConformanceFailure failure);

    /// <summary>The answer to a request that is not a model call: listing models, describing one.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The response, or null when the request is a model call.</returns>
    public virtual HttpResponseMessage? Other(ConformanceRequest request) => null;

    /// <summary>Whether a request is an embeddings call.</summary>
    /// <param name="request">The request.</param>
    /// <returns>Whether it is.</returns>
    public virtual bool IsEmbeddings(ConformanceRequest request) => request.Path.Contains("embed", StringComparison.OrdinalIgnoreCase);

    /// <summary>A JSON response.</summary>
    protected static HttpResponseMessage JsonResponse(object body, HttpStatusCode status = HttpStatusCode.OK, string? requestId = "req_conformance") =>
        Response(JsonSerializer.Serialize(body), "application/json", status, requestId);

    /// <summary>A response with a body.</summary>
    protected static HttpResponseMessage Response(string body, string mediaType, HttpStatusCode status = HttpStatusCode.OK, string? requestId = "req_conformance")
    {
        // A body that cannot seek, as one read from a socket is: SDKs treat a seekable body differently.
        var content = new StreamContent(new NetworkLikeStream(Encoding.UTF8.GetBytes(body)));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType) { CharSet = "utf-8" };
        var response = new HttpResponseMessage(status) { Content = content };
        if (requestId is not null)
        {
            response.Headers.TryAddWithoutValidation("request-id", requestId);
            response.Headers.TryAddWithoutValidation("x-request-id", requestId);
        }

        return response;
    }

    /// <summary>Adds the retry-after header of a failure.</summary>
    protected static HttpResponseMessage WithRetryAfter(HttpResponseMessage response, ConformanceFailure failure)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(failure);
        if (failure.RetryAfterSeconds is { } seconds)
        {
            response.Headers.TryAddWithoutValidation("retry-after", seconds.ToString(CultureInfo.InvariantCulture));
        }

        return response;
    }

    /// <summary>The text chunks of a streamed answer.</summary>
    protected static IEnumerable<string> Chunks(ScriptedResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var text = response.Text ?? string.Empty;
        var size = Math.Max(1, response.ChunkSize);
        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    /// <summary>The tool arguments of a call, as JSON text.</summary>
    protected static string Arguments(FunctionCallContent call) => JsonSerializer.Serialize(call?.Arguments ?? new Dictionary<string, object?>());
}

/// <summary>A read-only stream that cannot seek, like the body of a network response.</summary>
internal sealed class NetworkLikeStream(byte[] data) : Stream
{
    private readonly MemoryStream _inner = new(data, writable: false);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>A scripted HTTP endpoint that a provider reaches through the transport the gateway gives it, so every response and failure can be
/// produced on demand and every request is seen (design 10, section 7). It needs no socket and no network.</summary>
public sealed class ConformanceEndpoint : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<ConformanceRequest, HttpResponseMessage>> _script = new();
    private readonly ConcurrentQueue<ConformanceRequest> _requests = new();
    private readonly ConformanceWire _wire;

    /// <summary>Creates an endpoint that speaks a wire protocol.</summary>
    /// <param name="wire">The protocol.</param>
    public ConformanceEndpoint(ConformanceWire wire) => _wire = wire ?? throw new ArgumentNullException(nameof(wire));

    /// <summary>The model calls received, in order: listing and describing are left out.</summary>
    public IReadOnlyList<ConformanceRequest> Requests => _requests.ToList();

    /// <summary>The dimensions of the vectors the endpoint answers with.</summary>
    public int Dimensions { get; set; } = 16;

    /// <summary>A delay before each model answer.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Scripts a chat answer.</summary>
    /// <param name="response">The answer.</param>
    public void EnqueueChat(ScriptedResponse response) => _script.Enqueue(r => _wire.Chat(r, response));

    /// <summary>Scripts a failure.</summary>
    /// <param name="failure">The failure.</param>
    public void EnqueueFailure(ConformanceFailure failure) => _script.Enqueue(_ => _wire.Failure(failure));

    /// <summary>Scripts a raw response.</summary>
    /// <param name="respond">Makes the response.</param>
    public void Enqueue(Func<ConformanceRequest, HttpResponseMessage> respond) => _script.Enqueue(respond);

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => string.Join(",", g.SelectMany(h => h.Value)), StringComparer.OrdinalIgnoreCase);
        var received = new ConformanceRequest(request.Method.Method, request.RequestUri?.AbsolutePath ?? "/", body, headers);
        if (_wire.Other(received) is { } other)
        {
            return other;
        }

        _requests.Enqueue(received);
        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_script.TryDequeue(out var respond))
        {
            return respond(received);
        }

        if (_wire.IsEmbeddings(received))
        {
            var inputs = _wire.EmbeddingInputs(received);
            return _wire.Embeddings(received, inputs.Select(i => HashEmbeddingGenerator.Vector(i, Dimensions)).ToList(), inputs.Sum(i => Math.Max(1, (i.Length + 3) / 4)));
        }

        return _wire.Chat(received, ScriptedResponse.WithText("ok"));
    }
}

/// <summary>OpenAI's chat completions and embeddings, and endpoints that speak them.</summary>
public sealed class OpenAiWire : ConformanceWire
{
    /// <inheritdoc />
    public override HttpResponseMessage Chat(ConformanceRequest request, ScriptedResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        var model = request.Json?["model"]?.GetValue<string>() ?? "model";
        var finish = response.FinishReason == ChatFinishReason.ToolCalls ? "tool_calls" : response.FinishReason == ChatFinishReason.Length ? "length" : "stop";
        var usage = new
        {
            prompt_tokens = response.Usage?.InputTokenCount ?? 0,
            completion_tokens = response.Usage?.OutputTokenCount ?? 0,
            total_tokens = (response.Usage?.InputTokenCount ?? 0) + (response.Usage?.OutputTokenCount ?? 0),
            prompt_tokens_details = new { cached_tokens = response.Usage?.CachedInputTokenCount ?? 0 },
            completion_tokens_details = new { reasoning_tokens = response.Usage?.ReasoningTokenCount ?? 0 },
        };
        var toolCalls = response.ToolCalls.Select((c, i) => new { index = i, id = c.CallId, type = "function", function = new { name = c.Name, arguments = Arguments(c) } }).ToList();
        if (request.Json?["stream"]?.GetValue<bool>() != true)
        {
            return JsonResponse(new
            {
                id = "chatcmpl-1", @object = "chat.completion", created = 1_700_000_000, model,
                choices = new[] { new { index = 0, message = new { role = "assistant", content = response.Text, tool_calls = toolCalls.Count == 0 ? null : toolCalls }, finish_reason = finish } },
                usage = response.Usage is null ? null : usage,
            });
        }

        var sse = new StringBuilder();
        void Event(object chunk) => sse.Append("data: ").Append(JsonSerializer.Serialize(chunk)).Append("\n\n");
        object Chunk(object delta, string? finishReason) => new { id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1_700_000_000, model, choices = new[] { new { index = 0, delta, finish_reason = finishReason } } };
        var updates = 0;
        foreach (var piece in Chunks(response))
        {
            if (response.BreakAfterUpdates is { } b && updates >= b)
            {
                return Response(sse.ToString(), "text/event-stream");
            }

            Event(Chunk(new { role = "assistant", content = piece }, null));
            updates++;
        }

        foreach (var call in toolCalls)
        {
            Event(Chunk(new { tool_calls = new[] { call } }, null));
            updates++;
        }

        if (response.BreakAfterUpdates is { } breakAfter && updates >= breakAfter)
        {
            return Response(sse.ToString(), "text/event-stream");
        }

        Event(Chunk(new { }, finish));
        if (response.Usage is not null)
        {
            Event(new { id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1_700_000_000, model, choices = Array.Empty<object>(), usage });
        }

        sse.Append("data: [DONE]\n\n");
        return Response(sse.ToString(), "text/event-stream");
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> EmbeddingInputs(ConformanceRequest request)
    {
        var input = request?.Json?["input"];
        return input is JsonArray array ? array.Select(n => n!.GetValue<string>()).ToList() : input is null ? [] : [input.GetValue<string>()];
    }

    /// <inheritdoc />
    public override HttpResponseMessage Embeddings(ConformanceRequest request, IReadOnlyList<float[]> vectors, int inputTokens)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(vectors);
        var base64 = request.Json?["encoding_format"]?.GetValue<string>() == "base64";
        var dimensions = request.Json?["dimensions"]?.GetValue<int>();
        return JsonResponse(new
        {
            @object = "list",
            model = request.Json?["model"]?.GetValue<string>() ?? "model",
            data = vectors.Select((v, i) =>
            {
                var vector = dimensions is { } d && d < v.Length ? v[..d] : v;
                return new { @object = "embedding", index = i, embedding = base64 ? (object)Convert.ToBase64String(vector.SelectMany(BitConverter.GetBytes).ToArray()) : vector };
            }).ToList(),
            usage = new { prompt_tokens = inputTokens, total_tokens = inputTokens },
        });
    }

    /// <inheritdoc />
    public override HttpResponseMessage Failure(ConformanceFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return WithRetryAfter(JsonResponse(new { error = new { message = "scripted failure", type = failure.ErrorType ?? "error", code = failure.ErrorType } }, (HttpStatusCode)failure.Status), failure);
    }

    /// <inheritdoc />
    public override HttpResponseMessage? Other(ConformanceRequest request) =>
        request?.Method == "GET" && request.Path.EndsWith("/models", StringComparison.Ordinal)
            ? JsonResponse(new { @object = "list", data = new[] { new { id = "conformance-model", @object = "model", created = 0, owned_by = "conformance" } } })
            : null;
}

/// <summary>Anthropic's messages API.</summary>
public sealed class AnthropicWire : ConformanceWire
{
    /// <inheritdoc />
    public override HttpResponseMessage Chat(ConformanceRequest request, ScriptedResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        var model = request.Json?["model"]?.GetValue<string>() ?? "model";
        var stop = response.FinishReason == ChatFinishReason.ToolCalls ? "tool_use" : response.FinishReason == ChatFinishReason.Length ? "max_tokens" : "end_turn";
        var cacheRead = response.Usage?.CachedInputTokenCount ?? 0;
        var cacheWrite = response.Usage?.AdditionalCounts is { } counts && counts.TryGetValue(GatewayKeys.CacheWriteTokens, out var w) ? w : 0;
        var uncached = Math.Max(0, (response.Usage?.InputTokenCount ?? 0) - cacheRead - cacheWrite);
        var usage = new { input_tokens = uncached, output_tokens = response.Usage?.OutputTokenCount ?? 0, cache_read_input_tokens = cacheRead, cache_creation_input_tokens = cacheWrite };
        var content = new List<object>();
        if (response.Text is not null)
        {
            content.Add(new { type = "text", text = response.Text });
        }

        content.AddRange(response.ToolCalls.Select(c => new { type = "tool_use", id = c.CallId, name = c.Name, input = c.Arguments ?? new Dictionary<string, object?>() }));
        if (request.Json?["stream"]?.GetValue<bool>() != true)
        {
            return JsonResponse(new { id = "msg_1", type = "message", role = "assistant", model, content, stop_reason = stop, stop_sequence = (string?)null, usage });
        }

        var sse = new StringBuilder();
        void Event(string name, object data) => sse.Append("event: ").Append(name).Append("\ndata: ").Append(JsonSerializer.Serialize(data)).Append("\n\n");
        Event("message_start", new
        {
            type = "message_start",
            message = new { id = "msg_1", type = "message", role = "assistant", model, content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null,
                usage = new { input_tokens = uncached, output_tokens = 1, cache_read_input_tokens = cacheRead, cache_creation_input_tokens = cacheWrite } },
        });
        var updates = 0;
        var index = 0;
        if (response.Text is not null)
        {
            Event("content_block_start", new { type = "content_block_start", index, content_block = new { type = "text", text = string.Empty } });
            foreach (var piece in Chunks(response))
            {
                if (response.BreakAfterUpdates is { } b && updates >= b)
                {
                    return Response(sse.ToString(), "text/event-stream");
                }

                Event("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "text_delta", text = piece } });
                updates++;
            }

            Event("content_block_stop", new { type = "content_block_stop", index });
            index++;
        }

        foreach (var call in response.ToolCalls)
        {
            Event("content_block_start", new { type = "content_block_start", index, content_block = new { type = "tool_use", id = call.CallId, name = call.Name, input = new { } } });
            Event("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "input_json_delta", partial_json = Arguments(call) } });
            Event("content_block_stop", new { type = "content_block_stop", index });
            index++;
            updates++;
        }

        if (response.BreakAfterUpdates is { } breakAfter && updates >= breakAfter)
        {
            return Response(sse.ToString(), "text/event-stream");
        }

        Event("message_delta", new { type = "message_delta", delta = new { stop_reason = stop, stop_sequence = (string?)null }, usage = new { output_tokens = response.Usage?.OutputTokenCount ?? 0 } });
        Event("message_stop", new { type = "message_stop" });
        return Response(sse.ToString(), "text/event-stream");
    }

    /// <inheritdoc />
    public override HttpResponseMessage Failure(ConformanceFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var type = failure.ErrorType ?? failure.Status switch
        {
            401 => "authentication_error", 403 => "permission_error", 404 => "not_found_error", 413 => "request_too_large", 429 => "rate_limit_error",
            529 => "overloaded_error", >= 500 => "api_error", _ => "invalid_request_error",
        };
        return WithRetryAfter(JsonResponse(new { type = "error", error = new { type, message = "scripted failure" } }, (HttpStatusCode)failure.Status), failure);
    }

    /// <inheritdoc />
    public override HttpResponseMessage? Other(ConformanceRequest request) =>
        request?.Method == "GET" && request.Path.Contains("/models", StringComparison.Ordinal)
            ? JsonResponse(new
            {
                data = new[] { new { type = "model", id = "claude-conformance", display_name = "Conformance", created_at = "2025-01-01T00:00:00Z" } },
                has_more = false, first_id = "claude-conformance", last_id = "claude-conformance",
            })
            : null;
}

/// <summary>Ollama's chat, embed, tags and show endpoints.</summary>
public sealed class OllamaWire : ConformanceWire
{
    /// <inheritdoc />
    public override HttpResponseMessage Chat(ConformanceRequest request, ScriptedResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        var model = request.Json?["model"]?.GetValue<string>() ?? "model";
        var toolCalls = response.ToolCalls.Select(c => new { function = new { name = c.Name, arguments = c.Arguments ?? new Dictionary<string, object?>() } }).ToList();
        object Final(string content) => new
        {
            model, created_at = "2025-01-01T00:00:00Z", message = new { role = "assistant", content, tool_calls = toolCalls.Count == 0 ? null : toolCalls },
            done = true, done_reason = response.FinishReason == ChatFinishReason.Length ? "length" : "stop",
            prompt_eval_count = response.Usage?.InputTokenCount ?? 0, eval_count = response.Usage?.OutputTokenCount ?? 0,
        };
        if (request.Json?["stream"]?.GetValue<bool>() == false)
        {
            return JsonResponse(Final(response.Text ?? string.Empty));
        }

        var lines = new StringBuilder();
        var updates = 0;
        foreach (var piece in Chunks(response))
        {
            if (response.BreakAfterUpdates is { } b && updates >= b)
            {
                return Response(lines.ToString(), "application/x-ndjson");
            }

            lines.Append(JsonSerializer.Serialize(new { model, created_at = "2025-01-01T00:00:00Z", message = new { role = "assistant", content = piece }, done = false })).Append('\n');
            updates++;
        }

        if (response.BreakAfterUpdates is { } breakAfter && updates >= breakAfter)
        {
            return Response(lines.ToString(), "application/x-ndjson");
        }

        lines.Append(JsonSerializer.Serialize(Final(string.Empty))).Append('\n');
        return Response(lines.ToString(), "application/x-ndjson");
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> EmbeddingInputs(ConformanceRequest request)
    {
        var input = request?.Json?["input"];
        return input is JsonArray array ? array.Select(n => n!.GetValue<string>()).ToList() : input is null ? [] : [input.GetValue<string>()];
    }

    /// <inheritdoc />
    public override HttpResponseMessage Embeddings(ConformanceRequest request, IReadOnlyList<float[]> vectors, int inputTokens)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonResponse(new { model = request.Json?["model"]?.GetValue<string>() ?? "model", embeddings = vectors, prompt_eval_count = inputTokens });
    }

    /// <inheritdoc />
    public override HttpResponseMessage Failure(ConformanceFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return WithRetryAfter(JsonResponse(new { error = failure.ErrorType ?? "scripted failure" }, (HttpStatusCode)failure.Status), failure);
    }

    /// <inheritdoc />
    public override HttpResponseMessage? Other(ConformanceRequest request)
    {
        if (request?.Path == "/api/tags")
        {
            return JsonResponse(new { models = new[] { new { name = "llama3.2:3b", model = "llama3.2:3b", modified_at = "2025-01-01T00:00:00Z", size = 1, digest = "sha256:0" } } });
        }

        if (request?.Path == "/api/show")
        {
            return JsonResponse(new
            {
                modelfile = string.Empty, parameters = string.Empty, template = string.Empty,
                details = new { format = "gguf", family = "llama", parameter_size = "3B", quantization_level = "Q4" },
                model_info = new Dictionary<string, object> { ["general.architecture"] = "llama", ["llama.context_length"] = 131072, ["llama.embedding_length"] = 3072 },
                capabilities = new[] { "completion", "tools" },
            });
        }

        return null;
    }
}
