using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Prism.Gateway.Server;

/// <summary>A chat request read from OpenAI's wire form.</summary>
/// <param name="Model">The model field.</param>
/// <param name="Messages">The messages.</param>
/// <param name="Options">The options.</param>
/// <param name="Stream">Whether the caller asked for a stream.</param>
public sealed record WireChatRequest(string Model, IList<ChatMessage> Messages, ChatOptions Options, bool Stream);

/// <summary>An embeddings request read from OpenAI's wire form.</summary>
/// <param name="Model">The model field.</param>
/// <param name="Inputs">The inputs.</param>
/// <param name="Base64">Whether the caller asked for <c>base64</c> encoding.</param>
/// <param name="Dimensions">The dimensions asked for.</param>
public sealed record WireEmbeddingRequest(string Model, IReadOnlyList<string> Inputs, bool Base64, int? Dimensions);

/// <summary>Thrown for a request body that does not follow the wire form; answered with 400.</summary>
/// <param name="message">What is wrong.</param>
public sealed class WireFormatException(string message) : Exception(message);

/// <summary>Between the JSON of OpenAI's API and the types of <c>Microsoft.Extensions.AI</c> (design 07, section 7).</summary>
public static class OpenAiWireMapper
{
    /// <summary>Reads a chat completion request.</summary>
    /// <param name="body">The body.</param>
    /// <returns>The request.</returns>
    /// <exception cref="WireFormatException">The body does not follow the wire form.</exception>
    public static WireChatRequest ReadChat(JsonElement body)
    {
        var model = RequiredString(body, "model");
        if (!body.TryGetProperty("messages", out var messagesElement) || messagesElement.ValueKind != JsonValueKind.Array)
        {
            throw new WireFormatException("The field 'messages' is required and must be an array.");
        }

        var messages = messagesElement.EnumerateArray().Select(ReadMessage).ToList();
        var options = new ChatOptions();
        if (Number(body, "temperature") is { } temperature)
        {
            options.Temperature = (float)temperature;
        }

        if (Number(body, "top_p") is { } topP)
        {
            options.TopP = (float)topP;
        }

        if ((Number(body, "max_completion_tokens") ?? Number(body, "max_tokens")) is { } max)
        {
            options.MaxOutputTokens = (int)max;
        }

        if (Number(body, "seed") is { } seed)
        {
            options.Seed = (long)seed;
        }

        if (body.TryGetProperty("stop", out var stop))
        {
            options.StopSequences = stop.ValueKind switch
            {
                JsonValueKind.String => [stop.GetString()!],
                JsonValueKind.Array => stop.EnumerateArray().Select(s => s.GetString()!).ToList(),
                _ => null,
            };
        }

        if (body.TryGetProperty("parallel_tool_calls", out var parallel) && parallel.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            options.AllowMultipleToolCalls = parallel.GetBoolean();
        }

        if (body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
        {
            options.Tools = tools.EnumerateArray().Select(ReadTool).ToList();
        }

        if (body.TryGetProperty("tool_choice", out var choice))
        {
            options.ToolMode = choice.ValueKind switch
            {
                JsonValueKind.String when choice.GetString() == "none" => ChatToolMode.None,
                JsonValueKind.String when choice.GetString() == "required" => ChatToolMode.RequireAny,
                JsonValueKind.String => ChatToolMode.Auto,
                JsonValueKind.Object => ChatToolMode.RequireSpecific(choice.GetProperty("function").GetProperty("name").GetString()!),
                _ => null,
            };
        }

        if (body.TryGetProperty("response_format", out var format) && format.ValueKind == JsonValueKind.Object)
        {
            var type = format.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "json_schema" && format.TryGetProperty("json_schema", out var js))
            {
                options.ResponseFormat = ChatResponseFormat.ForJsonSchema(js.GetProperty("schema").Clone(),
                    js.TryGetProperty("name", out var n) ? n.GetString() : null, js.TryGetProperty("description", out var d) ? d.GetString() : null);
            }
            else if (type == "json_object")
            {
                options.ResponseFormat = ChatResponseFormat.Json;
            }
        }

        var stream = body.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
        return new WireChatRequest(model, messages, options, stream);
    }

    /// <summary>Reads an embeddings request.</summary>
    /// <param name="body">The body.</param>
    /// <returns>The request.</returns>
    /// <exception cref="WireFormatException">The body does not follow the wire form.</exception>
    public static WireEmbeddingRequest ReadEmbeddings(JsonElement body)
    {
        var model = RequiredString(body, "model");
        if (!body.TryGetProperty("input", out var input))
        {
            throw new WireFormatException("The field 'input' is required.");
        }

        IReadOnlyList<string> inputs = input.ValueKind switch
        {
            JsonValueKind.String => [input.GetString()!],
            JsonValueKind.Array => input.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String ? i.GetString()! : throw new WireFormatException("Only text inputs are accepted.")).ToList(),
            _ => throw new WireFormatException("The field 'input' must be a string or an array of strings."),
        };
        var base64 = body.TryGetProperty("encoding_format", out var f) && f.GetString() == "base64";
        var dimensions = Number(body, "dimensions") is { } dims ? (int?)dims : null;
        return new WireEmbeddingRequest(model, inputs, base64, dimensions);
    }

    /// <summary>A whole response in the wire form.</summary>
    /// <param name="response">The response.</param>
    /// <param name="model">The model field to report.</param>
    /// <param name="created">The time, in Unix seconds.</param>
    /// <returns>The JSON.</returns>
    public static JsonObject WriteChat(ChatResponse response, string model, long created)
    {
        ArgumentNullException.ThrowIfNull(response);
        var contents = response.Messages.SelectMany(m => m.Contents).ToList();
        var message = new JsonObject { ["role"] = "assistant", ["content"] = Text(contents) };
        var calls = contents.OfType<FunctionCallContent>().ToList();
        if (calls.Count > 0)
        {
            message["tool_calls"] = new JsonArray(calls.Select((c, i) => (JsonNode)ToolCall(c, null)).ToArray());
        }

        return new JsonObject
        {
            ["id"] = response.ResponseId ?? "chatcmpl-" + Guid.NewGuid().ToString("N"),
            ["object"] = "chat.completion",
            ["created"] = created,
            ["model"] = response.ModelId ?? model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = Finish(response.FinishReason ?? ChatFinishReason.Stop) }),
            ["usage"] = Usage(response.Usage),
        };
    }

    /// <summary>A streamed update in the wire form, or null when the update carries nothing the wire shows.</summary>
    /// <param name="update">The update.</param>
    /// <param name="id">The stream's identifier.</param>
    /// <param name="model">The model field to report.</param>
    /// <param name="created">The time, in Unix seconds.</param>
    /// <param name="toolIndex">The index of the next tool call; advanced for each call written.</param>
    /// <returns>The chunk, or null.</returns>
    public static JsonObject? WriteChunk(ChatResponseUpdate update, string id, string model, long created, ref int toolIndex)
    {
        ArgumentNullException.ThrowIfNull(update);
        var delta = new JsonObject();
        if (update.Role is { } role)
        {
            delta["role"] = role == ChatRole.Assistant ? "assistant" : role.Value;
        }

        var text = Text(update.Contents);
        if (text is not null)
        {
            delta["content"] = text;
        }

        var calls = update.Contents.OfType<FunctionCallContent>().ToList();
        if (calls.Count > 0)
        {
            var array = new JsonArray();
            foreach (var call in calls)
            {
                array.Add(ToolCall(call, toolIndex++));
            }

            delta["tool_calls"] = array;
        }

        if (text is null && calls.Count == 0 && update.FinishReason is null)
        {
            return null;
        }

        return new JsonObject
        {
            ["id"] = id,
            ["object"] = "chat.completion.chunk",
            ["created"] = created,
            ["model"] = update.ModelId ?? model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = update.FinishReason is { } f ? Finish(f) : null }),
        };
    }

    /// <summary>The usage in the wire form.</summary>
    /// <param name="usage">The usage.</param>
    /// <returns>The JSON, or null.</returns>
    public static JsonObject? Usage(UsageDetails? usage) => usage is null ? null : new JsonObject
    {
        ["prompt_tokens"] = usage.InputTokenCount ?? 0,
        ["completion_tokens"] = usage.OutputTokenCount ?? 0,
        ["total_tokens"] = usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0),
        ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = usage.CachedInputTokenCount ?? 0 },
        ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = usage.ReasoningTokenCount ?? 0 },
    };

    /// <summary>Embeddings in the wire form.</summary>
    /// <param name="embeddings">The vectors.</param>
    /// <param name="model">The model field to report.</param>
    /// <param name="base64">Whether to encode as base64.</param>
    /// <returns>The JSON.</returns>
    public static JsonObject WriteEmbeddings(GeneratedEmbeddings<Embedding<float>> embeddings, string model, bool base64)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        var data = new JsonArray();
        for (var i = 0; i < embeddings.Count; i++)
        {
            var vector = embeddings[i].Vector.ToArray();
            JsonNode value = base64
                ? JsonValue.Create(Convert.ToBase64String(vector.SelectMany(BitConverter.GetBytes).ToArray()))
                : new JsonArray(vector.Select(v => (JsonNode)JsonValue.Create(v)).ToArray());
            data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = value });
        }

        var tokens = embeddings.Usage?.InputTokenCount ?? 0;
        return new JsonObject
        {
            ["object"] = "list",
            ["data"] = data,
            ["model"] = model,
            ["usage"] = new JsonObject { ["prompt_tokens"] = tokens, ["total_tokens"] = embeddings.Usage?.TotalTokenCount ?? tokens },
        };
    }

    private static ChatMessage ReadMessage(JsonElement element)
    {
        var roleName = RequiredString(element, "role");
        var role = roleName switch
        {
            "system" or "developer" => ChatRole.System,
            "user" => ChatRole.User,
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            _ => throw new WireFormatException($"The role '{roleName}' is not supported."),
        };
        var contents = new List<AIContent>();
        if (role == ChatRole.Tool)
        {
            var callId = element.TryGetProperty("tool_call_id", out var id) ? id.GetString() ?? string.Empty : throw new WireFormatException("A tool message needs 'tool_call_id'.");
            contents.Add(new FunctionResultContent(callId, element.TryGetProperty("content", out var result) ? ContentText(result) : null));
            return new ChatMessage(role, contents);
        }

        if (element.TryGetProperty("content", out var content))
        {
            switch (content.ValueKind)
            {
                case JsonValueKind.String:
                    contents.Add(new TextContent(content.GetString()));
                    break;
                case JsonValueKind.Array:
                    foreach (var part in content.EnumerateArray())
                    {
                        var type = part.TryGetProperty("type", out var t) ? t.GetString() : null;
                        if (type == "text")
                        {
                            contents.Add(new TextContent(part.GetProperty("text").GetString()));
                        }
                        else if (type == "image_url")
                        {
                            var url = part.GetProperty("image_url").GetProperty("url").GetString()!;
                            contents.Add(url.StartsWith("data:", StringComparison.Ordinal) ? new DataContent(url) : new UriContent(new Uri(url), "image/*"));
                        }
                        else
                        {
                            throw new WireFormatException($"The content part type '{type}' is not supported.");
                        }
                    }

                    break;
            }
        }

        if (element.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in calls.EnumerateArray())
            {
                var function = call.GetProperty("function");
                var arguments = function.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(a.GetString())
                    ? JsonSerializer.Deserialize<Dictionary<string, object?>>(a.GetString()!)
                    : null;
                contents.Add(new FunctionCallContent(call.GetProperty("id").GetString()!, function.GetProperty("name").GetString()!, arguments));
            }
        }

        return new ChatMessage(role, contents);
    }

    private static AITool ReadTool(JsonElement element)
    {
        var function = element.GetProperty("function");
        var schema = function.TryGetProperty("parameters", out var p) ? p.Clone() : JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;
        return AIFunctionFactory.CreateDeclaration(function.GetProperty("name").GetString()!,
            function.TryGetProperty("description", out var d) ? d.GetString() : null, schema);
    }

    private static JsonObject ToolCall(FunctionCallContent call, int? index)
    {
        var json = new JsonObject
        {
            ["id"] = call.CallId,
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()) },
        };
        if (index is { } i)
        {
            json["index"] = i;
        }

        return json;
    }

    private static string? Text(IEnumerable<AIContent> contents)
    {
        var texts = contents.OfType<TextContent>().Select(t => t.Text).ToList();
        return texts.Count == 0 ? null : string.Concat(texts);
    }

    private static string ContentText(JsonElement content) => content.ValueKind == JsonValueKind.String
        ? content.GetString() ?? string.Empty
        : string.Concat(content.EnumerateArray().Where(p => p.TryGetProperty("text", out _)).Select(p => p.GetProperty("text").GetString()));

    private static string Finish(ChatFinishReason reason) =>
        reason == ChatFinishReason.Length ? "length" : reason == ChatFinishReason.ToolCalls ? "tool_calls" : reason == ChatFinishReason.ContentFilter ? "content_filter" : "stop";

    private static string RequiredString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : throw new WireFormatException($"The field '{name}' is required and must be a string.");

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    internal static long UnixSeconds(DateTimeOffset at) => at.ToUnixTimeSeconds();

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
