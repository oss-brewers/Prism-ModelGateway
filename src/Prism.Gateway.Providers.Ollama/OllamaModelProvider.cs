using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Prism.Gateway.Providers;

namespace Prism.Gateway.Providers.Ollama;

/// <summary>The Ollama provider (<c>ollama</c>): chat and embeddings, for models that run locally (design 03, section 9).
/// The default endpoint is local and plain, so a connection must set <c>AllowInsecureTransport</c>.</summary>
public sealed class OllamaModelProvider : IChatModelProvider, IEmbeddingModelProvider
{
    /// <summary>The identifier.</summary>
    public const string ProviderId = "ollama";

    /// <inheritdoc />
    public string Id => ProviderId;

    /// <inheritdoc />
    public IReadOnlySet<ModelKind> Kinds { get; } = new HashSet<ModelKind> { ModelKind.Chat, ModelKind.Embedding };

    /// <inheritdoc />
    public ConnectionSchema Schema { get; } = new(
    [
        new("KeepAlive", "How long the server keeps a model loaded after a call, such as 5m.", false, null),
        new("NumCtx", "The context length the server allocates for a model.", false, null),
    ], CredentialRequired: false, new Uri("http://localhost:11434/"));

    /// <summary>The package's error table.</summary>
    public ProviderErrorMap ErrorMap { get; } = new(ProviderId);

    /// <summary>Ollama ships no table: the server describes its own models.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>No descriptors.</returns>
    public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) => [];

    /// <summary>The server's own description of a model: its capabilities, context length and embedding size. The catalogue's third source.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="model">The model.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The descriptor, or null when the server does not have the model.</returns>
    public async ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var http = ProviderHttp.CreateClient(connection);
        try
        {
            using var response = await http.PostAsJsonAsync(new Uri(connection.Endpoint, "api/show"), new { model }, ct);
            if ((int)response.StatusCode == 404)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw ErrorMap.Map(new ProviderFailure((int)response.StatusCode, null, response.Headers), new ModelRef(connection.Name, model));
            }

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return ToDescriptor(new ModelRef(connection.Name, model), document.RootElement);
        }
        catch (Exception ex) when (ex is not ModelException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            throw ErrorMap.MapTransport(ex, new ModelRef(connection.Name, model));
        }
    }

    /// <summary>Reads the answer of <c>/api/show</c>.</summary>
    /// <param name="reference">The model.</param>
    /// <param name="show">The answer.</param>
    /// <returns>The descriptor.</returns>
    public static ModelDescriptor ToDescriptor(ModelRef reference, JsonElement show)
    {
        var names = show.TryGetProperty("capabilities", out var caps) ? caps.EnumerateArray().Select(c => c.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        int? context = null, embedding = null;
        if (show.TryGetProperty("model_info", out var info))
        {
            foreach (var property in info.EnumerateObject())
            {
                if (property.Name.EndsWith(".context_length", StringComparison.Ordinal) && property.Value.TryGetInt32(out var c))
                {
                    context = c;
                }
                else if (property.Name.EndsWith(".embedding_length", StringComparison.Ordinal) && property.Value.TryGetInt32(out var e))
                {
                    embedding = e;
                }
            }
        }

        var isEmbedding = names.Contains("embedding") && !names.Contains("completion");
        var capabilities = isEmbedding ? ModelCapabilities.None : ModelCapabilities.Streaming;
        if (names.Contains("tools"))
        {
            capabilities |= ModelCapabilities.Tools;
        }

        if (names.Contains("vision"))
        {
            capabilities |= ModelCapabilities.ImageInput;
        }

        if (names.Contains("thinking"))
        {
            capabilities |= ModelCapabilities.Reasoning;
        }

        return new ModelDescriptor(reference, isEmbedding ? ModelKind.Embedding : ModelKind.Chat, capabilities, context, null, isEmbedding ? embedding : null);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var http = ProviderHttp.CreateClient(connection);
        try
        {
            using var response = await http.GetAsync(new Uri(connection.Endpoint, "api/tags"), ct);
            if (!response.IsSuccessStatusCode)
            {
                throw ErrorMap.Map(new ProviderFailure((int)response.StatusCode, null, response.Headers), null);
            }

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return document.RootElement.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()!).ToList();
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
        IChatClient client = new OllamaApiClient(observer.CreateClient(connection.Endpoint), model.Reference.Model);
        return new OllamaErrorMappingChatClient(new OllamaSettingsChatClient(client, connection), model.Reference, this);
    }

    /// <inheritdoc />
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(model);
        IEmbeddingGenerator<string, Embedding<float>> generator = new OllamaApiClient(ProviderHttp.CreateClient(connection), model.Reference.Model);
        return new OllamaErrorMappingEmbeddingGenerator(generator, model.Reference, this);
    }

    /// <summary>Maps an exception of the client library.</summary>
    /// <param name="exception">The exception.</param>
    /// <param name="model">The model.</param>
    /// <returns>A gateway exception.</returns>
    public ModelException Map(Exception exception, ModelRef? model)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var notFound = exception.GetType().Name.Contains("ModelDoesNotExist", StringComparison.Ordinal)
            || exception.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) && exception.Message.Contains("model", StringComparison.OrdinalIgnoreCase);
        if (notFound)
        {
            return new ModelRequestException($"ollama: the server does not have the model '{model}'.", model, exception) { Detail = "model_not_found" };
        }

        var headers = FailedResponseObserver.LastFailureHeaders;
        if ((ProviderHttp.StatusOf(exception) ?? FailedResponseObserver.LastFailureStatus) is { } status)
        {
            return Detailed(ErrorMap.Map(new ProviderFailure(status, null, headers), model, exception), status);
        }

        // OllamaSharp reports a failed status as an exception whose message holds the status code.
        foreach (var code in new[] { 401, 403, 429, 408, 504, 500, 502, 503, 400, 404, 413, 422 })
        {
            if (exception.Message.Contains(code.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return Detailed(ErrorMap.Map(new ProviderFailure(code, null, headers), model, exception), code);
            }
        }

        return ErrorMap.MapTransport(exception, model);
    }

    /// <summary>A 404 from the chat or embed endpoint means the server does not have the model.</summary>
    private static ModelException Detailed(ModelException exception, int status)
    {
        if (status == 404 && exception is ModelRequestException)
        {
            exception.Detail ??= "model_not_found";
        }

        return exception;
    }
}

/// <summary>Passes the connection's <c>KeepAlive</c> and <c>NumCtx</c> to the server.</summary>
internal sealed class OllamaSettingsChatClient(IChatClient inner, ConnectionContext connection) : DelegatingChatClient(inner)
{
    private readonly string? _keepAlive = connection.GetSetting("KeepAlive");
    private readonly int? _numCtx = int.TryParse(connection.GetSetting("NumCtx"), CultureInfo.InvariantCulture, out var n) ? n : null;

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(messages, With(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(messages, With(options), cancellationToken);

    private ChatOptions? With(ChatOptions? options)
    {
        if (_keepAlive is null && _numCtx is null)
        {
            return options;
        }

        var copy = options?.Clone() ?? new ChatOptions();
        copy.AdditionalProperties ??= [];
        if (_keepAlive is not null)
        {
            copy.AdditionalProperties.TryAdd("keep_alive", _keepAlive);
        }

        if (_numCtx is not null)
        {
            copy.AdditionalProperties.TryAdd("num_ctx", _numCtx.Value);
        }

        return copy;
    }
}

/// <summary>The package's outermost chat decorator.</summary>
internal sealed class OllamaErrorMappingChatClient(IChatClient inner, ModelRef model, OllamaModelProvider provider) : ErrorMappingChatClientBase(inner, model)
{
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

    protected override ModelException Map(Exception exception) => provider.Map(exception, Model);
}

/// <summary>The package's outermost embedding decorator.</summary>
internal sealed class OllamaErrorMappingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, ModelRef model, OllamaModelProvider provider)
    : ErrorMappingEmbeddingGeneratorBase(inner, model)
{
    protected override ModelException Map(Exception exception) => provider.Map(exception, Model);
}
