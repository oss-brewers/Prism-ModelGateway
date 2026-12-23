using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Microsoft.Extensions.AI;
using Prism.Gateway.Providers;

namespace Prism.Gateway.Providers.Anthropic;

/// <summary>The Anthropic provider (<c>anthropic</c>): chat (design 03, section 9).</summary>
public sealed class AnthropicModelProvider : IChatModelProvider
{
    /// <summary>The identifier.</summary>
    public const string ProviderId = "anthropic";

    /// <summary>The API version header sent when the connection sets none.</summary>
    public const string DefaultApiVersion = "2023-06-01";

    /// <inheritdoc />
    public string Id => ProviderId;

    /// <inheritdoc />
    public IReadOnlySet<ModelKind> Kinds { get; } = new HashSet<ModelKind> { ModelKind.Chat };

    /// <inheritdoc />
    public ConnectionSchema Schema { get; } = new(
    [
        new("Version", "The anthropic-version header.", false, DefaultApiVersion),
        new("Beta", "Beta flags for the anthropic-beta header, separated by commas.", false, null),
    ], CredentialRequired: true, new Uri("https://api.anthropic.com/"));

    /// <summary>The package's error table: the rows of design 03, section 10, with the vendor's overloaded answer as throttled.</summary>
    public ProviderErrorMap ErrorMap { get; } = new ProviderErrorMap(ProviderId)
        .MapType("overloaded_error", (message, model, failure) => new ModelThrottledException(message, model, failure.RetryAfter));

    /// <inheritdoc />
    public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) => AnthropicModels.Table(connection);

    /// <inheritdoc />
    public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct) => ValueTask.FromResult<ModelDescriptor?>(null);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var http = ProviderHttp.CreateClient(connection);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(connection.Endpoint, "v1/models?limit=1000"));
        AddHeaders(request.Headers, connection);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw ErrorMap.Map(new ProviderFailure((int)response.StatusCode, null, response.Headers), null);
            }

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return document.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToList();
        }
        catch (Exception ex) when (ex is not ModelException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            throw ErrorMap.MapTransport(ex, null);
        }
    }

    /// <inheritdoc />
    public ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct) =>
        ProviderHttp.CheckAsync(connection, ErrorMap, async token => (await ListModelsAsync(connection, token)).Count, ct);

    /// <inheritdoc />
    public IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(model);
        var observer = new FailedResponseObserver(connection.Transport);
        var http = observer.CreateClient();
        var headers = new Dictionary<string, string> { ["anthropic-version"] = connection.GetSetting("Version", DefaultApiVersion)! };
        if (connection.GetSetting("Beta") is { } beta)
        {
            headers["anthropic-beta"] = beta;
        }

        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = connection.Credential?.Reveal() ?? string.Empty,
            BaseUrl = connection.Endpoint.ToString().TrimEnd('/'),
            HttpClient = http,
            MaxRetries = 0,
            Timeout = Timeout.InfiniteTimeSpan,
            ExtraHeaders = headers,
        });
        var chat = client.AsIChatClient(model.Reference.Model, model.MaxOutputTokens ?? 4096);
        return new AnthropicErrorMappingChatClient(new AnthropicUsageChatClient(chat), model.Reference, this, observer);
    }

    /// <summary>Maps an exception of the SDK, with the response headers the observer saw.</summary>
    /// <param name="exception">The exception.</param>
    /// <param name="model">The model.</param>
    /// <param name="headers">The headers of the failed response, where seen.</param>
    /// <returns>A gateway exception.</returns>
    public ModelException Map(Exception exception, ModelRef? model, HttpResponseHeaders? headers = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            AnthropicOverloadedException overloaded => ErrorMap.Map(new ProviderFailure((int)overloaded.StatusCode, "overloaded_error", headers, overloaded.RequestID), model, exception),
            AnthropicApiException api => ErrorMap.Map(new ProviderFailure((int)api.StatusCode, null, headers, api.RequestID,
                api.ResponseBody?.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) == true ? "context_length_exceeded" : null), model, exception),
            AnthropicSseException or AnthropicInvalidDataException => new ModelResponseException($"anthropic: the response of '{model}' could not be read.", model, exception),
            AnthropicIOException io => ErrorMap.MapTransport(io.InnerException is { } inner ? inner : io, model),
            _ => ErrorMap.MapTransport(exception, model),
        };
    }

    private static void AddHeaders(HttpRequestHeaders headers, ConnectionContext connection)
    {
        headers.TryAddWithoutValidation("x-api-key", connection.Credential?.Reveal());
        headers.TryAddWithoutValidation("anthropic-version", connection.GetSetting("Version", DefaultApiVersion));
    }
}

/// <summary>Delivers usage in one form: the cache reads and writes are parts of the input count (GW-RES-8, design 04, section 2).</summary>
internal sealed class AnthropicUsageChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        Normalise(response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            foreach (var usage in update.Contents.OfType<UsageContent>())
            {
                Normalise(usage.Details);
            }

            yield return update;
        }
    }

    /// <summary>The vendor reports the uncached input alone, with the cache reads and writes beside it. The adapter of the SDK passes the
    /// counts on as it finds them; the input count is made whole here, once.</summary>
    internal static void Normalise(UsageDetails? usage)
    {
        if (usage is null || usage.AdditionalCounts?.ContainsKey(NormalisedKey) == true)
        {
            return;
        }

        var read = Count(usage, "cache_read_input_tokens", "CacheReadInputTokens") ?? usage.CachedInputTokenCount ?? 0;
        var write = Count(usage, "cache_creation_input_tokens", "CacheCreationInputTokens") ?? 0;
        if (usage.InputTokenCount is { } input && (read > 0 || write > 0) && !IncludesCache(usage))
        {
            usage.InputTokenCount = input + read + write;
        }

        usage.CachedInputTokenCount = read;
        usage.AdditionalCounts ??= [];
        usage.AdditionalCounts[GatewayKeys.CacheWriteTokens] = write;
        usage.AdditionalCounts[NormalisedKey] = 1;
    }

    private const string NormalisedKey = "prism.gateway.normalised";

    /// <summary>Whether the adapter already counted the cache in the input: its total then exceeds input plus output by nothing.</summary>
    private static bool IncludesCache(UsageDetails usage) =>
        usage.TotalTokenCount is { } total && total == (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0)
        && usage.CachedInputTokenCount is { } cached && cached <= (usage.InputTokenCount ?? 0) && Count(usage, "cache_read_input_tokens", "CacheReadInputTokens") is null;

    private static long? Count(UsageDetails usage, params string[] names)
    {
        foreach (var name in names)
        {
            if (usage.AdditionalCounts?.TryGetValue(name, out var value) == true)
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>The package's outermost decorator.</summary>
internal sealed class AnthropicErrorMappingChatClient(IChatClient inner, ModelRef model, AnthropicModelProvider provider, FailedResponseObserver observer)
    : ErrorMappingChatClientBase(inner, model)
{
    private readonly FailedResponseObserver _observer = observer;

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        FailedResponseObserver.Begin();
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        FailedResponseObserver.Begin();
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    protected override ModelException Map(Exception exception) => provider.Map(exception, Model, HeadersOf());

    private static HttpResponseHeaders? HeadersOf() => FailedResponseObserver.LastFailureHeaders;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _observer.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>The table that ships with the package.</summary>
internal static class AnthropicModels
{
    private const ModelCapabilities Claude = ModelCapabilities.Streaming | ModelCapabilities.Tools | ModelCapabilities.ParallelToolCalls
        | ModelCapabilities.StructuredOutput | ModelCapabilities.ImageInput | ModelCapabilities.FileInput | ModelCapabilities.PromptCaching;

    public static IReadOnlyList<ModelDescriptor> Table(string connection) =>
    [
        new(new ModelRef(connection, "claude-opus-5-5"), ModelKind.Chat, Claude | ModelCapabilities.Reasoning, 200_000, 64_000, null, "anthropic"),
        new(new ModelRef(connection, "claude-sonnet-5-5"), ModelKind.Chat, Claude | ModelCapabilities.Reasoning, 200_000, 64_000, null, "anthropic"),
        new(new ModelRef(connection, "claude-haiku-5-5"), ModelKind.Chat, Claude, 200_000, 32_000, null, "anthropic"),
        new(new ModelRef(connection, "claude-fable-5-2"), ModelKind.Chat, Claude | ModelCapabilities.Reasoning, 200_000, 64_000, null, "anthropic"),
        new(new ModelRef(connection, "claude-sonnet-4"), ModelKind.Chat, Claude | ModelCapabilities.Reasoning, 200_000, 64_000, null, "anthropic"),
        new(new ModelRef(connection, "claude-opus-4"), ModelKind.Chat, Claude | ModelCapabilities.Reasoning, 200_000, 32_000, null, "anthropic"),
    ];
}
