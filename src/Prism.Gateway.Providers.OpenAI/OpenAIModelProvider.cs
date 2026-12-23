using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using OpenAI;
using Prism.Gateway.Providers;

namespace Prism.Gateway.Providers.OpenAI;

/// <summary>The OpenAI provider (<c>openai</c>), and endpoints that speak its protocol (<c>openai-compatible</c>) (design 03, section 9).</summary>
public class OpenAIModelProvider : IChatModelProvider, IEmbeddingModelProvider, IConnectionCapabilityLimiter
{
    /// <summary>The identifier of the vendor's provider.</summary>
    public const string ProviderId = "openai";

    private static readonly string[] StableReasons = ["context_length_exceeded", "model_not_found", "content_filter", "invalid_tool_schema"];

    private static readonly IReadOnlyList<ConnectionSetting> Settings =
    [
        new("Organization", "The OpenAI organization the requests are billed to.", false, null),
        new("Project", "The OpenAI project the requests belong to.", false, null),
        new("Quirks:NoTools", "The endpoint does not support tools; models of the connection cannot declare Tools.", false, "false"),
        new("Quirks:NoJsonSchema", "The endpoint does not support JSON schema output; StructuredOutput cannot be declared.", false, "false"),
        new("Quirks:NoUsageInStream", "The endpoint reports no usage in a stream; the usage of a streamed call is unknown, never zero.", false, "false"),
        new("Quirks:ReasoningTag", "A tag, such as think, whose text is reasoning and is left out of the answer.", false, null),
    ];

    /// <summary>Creates the vendor's provider.</summary>
    public OpenAIModelProvider()
        : this(ProviderId, credentialRequired: true, new Uri("https://api.openai.com/v1/"))
    {
    }

    /// <summary>Creates a provider with an identifier, for the compatible variant.</summary>
    /// <param name="id">The identifier.</param>
    /// <param name="credentialRequired">Whether a connection must name a credential.</param>
    /// <param name="defaultEndpoint">The default endpoint, or null when a connection must name one.</param>
    protected OpenAIModelProvider(string id, bool credentialRequired, Uri? defaultEndpoint)
    {
        Id = id;
        Schema = new ConnectionSchema(Settings, credentialRequired, defaultEndpoint);
        ErrorMap = new ProviderErrorMap(id);
    }

    /// <inheritdoc />
    public string Id { get; }

    /// <inheritdoc />
    public IReadOnlySet<ModelKind> Kinds { get; } = new HashSet<ModelKind> { ModelKind.Chat, ModelKind.Embedding };

    /// <inheritdoc />
    public ConnectionSchema Schema { get; }

    /// <summary>The package's error table.</summary>
    public ProviderErrorMap ErrorMap { get; }

    /// <inheritdoc />
    public virtual IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) => OpenAIModels.Table(connection);

    /// <inheritdoc />
    public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct) => ValueTask.FromResult<ModelDescriptor?>(null);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            var models = await Client(connection).GetOpenAIModelClient().GetModelsAsync(ct);
            return models.Value.Select(m => m.Id).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw Map(ex, null);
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
        IChatClient client = Client(connection).GetChatClient(model.Reference.Model).AsIChatClient();
        var quirks = Quirks.From(connection.Settings);
        if (quirks.Any)
        {
            client = new QuirksChatClient(client, quirks);
        }

        return new OpenAIErrorMappingChatClient(client, model.Reference, this);
    }

    /// <inheritdoc />
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(model);
        var generator = Client(connection).GetEmbeddingClient(model.Reference.Model).AsIEmbeddingGenerator(model.EmbeddingDimensions);
        return new OpenAIErrorMappingEmbeddingGenerator(generator, model.Reference, this);
    }

    /// <inheritdoc />
    public ModelCapabilities Limit(IReadOnlyDictionary<string, string> settings, ModelCapabilities capabilities)
    {
        var quirks = Quirks.From(settings ?? new Dictionary<string, string>());
        if (quirks.NoTools)
        {
            capabilities &= ~(ModelCapabilities.Tools | ModelCapabilities.ParallelToolCalls);
        }

        if (quirks.NoJsonSchema)
        {
            capabilities &= ~ModelCapabilities.StructuredOutput;
        }

        return capabilities;
    }

    /// <summary>Maps an exception of the SDK.</summary>
    /// <param name="exception">The exception.</param>
    /// <param name="model">The model.</param>
    /// <returns>A gateway exception.</returns>
    public ModelException Map(Exception exception, ModelRef? model)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is ClientResultException result && result.Status > 0)
        {
            var response = result.GetRawResponse();
            string? retryAfter = null, requestId = null;
            response?.Headers.TryGetValue("retry-after", out retryAfter);
            response?.Headers.TryGetValue("x-request-id", out requestId);
            TimeSpan? retryAfterMs = null;
            if (response?.Headers.TryGetValue("retry-after-ms", out var ms) == true && double.TryParse(ms, System.Globalization.CultureInfo.InvariantCulture, out var millis))
            {
                retryAfterMs = TimeSpan.FromMilliseconds(millis);
            }

            var detail = response?.Content?.ToString() is { } body
                ? StableReasons.FirstOrDefault(r => body.Contains(r, StringComparison.Ordinal))
                : null;
            return ErrorMap.Map(new ProviderFailure(result.Status, null, null, requestId, detail) { RetryAfter = retryAfterMs ?? ProviderErrorMap.ParseRetryAfter(retryAfter) }, model, exception);
        }

        return exception is ClientResultException transport && transport.InnerException is { } inner ? ErrorMap.MapTransport(inner, model) : ErrorMap.MapTransport(exception, model);
    }

    private static OpenAIClient Client(ConnectionContext connection)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = connection.Endpoint,
            OrganizationId = connection.GetSetting("Organization"),
            ProjectId = connection.GetSetting("Project"),
            Transport = new HttpClientPipelineTransport(ProviderHttp.CreateClient(connection)),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = Timeout.InfiniteTimeSpan,
        };
        return new OpenAIClient(new ApiKeyCredential(connection.Credential?.Reveal() ?? "no-key"), options);
    }
}

/// <summary>An endpoint that speaks OpenAI's protocol (<c>openai-compatible</c>): a connection names its endpoint, and a credential is optional.</summary>
public sealed class OpenAICompatibleModelProvider : OpenAIModelProvider
{
    /// <summary>The identifier.</summary>
    public new const string ProviderId = "openai-compatible";

    /// <summary>Creates the provider.</summary>
    public OpenAICompatibleModelProvider()
        : base(ProviderId, credentialRequired: false, defaultEndpoint: null)
    {
    }

    /// <summary>A compatible endpoint has no shipped table: the operator's catalogue describes its models.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>No descriptors.</returns>
    public override IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) => [];
}

/// <summary>The declared differences of an endpoint that speaks OpenAI's protocol.</summary>
/// <param name="NoTools">No tools.</param>
/// <param name="NoJsonSchema">No JSON schema output.</param>
/// <param name="NoUsageInStream">No usage in a stream.</param>
/// <param name="ReasoningTag">A reasoning tag.</param>
public sealed record Quirks(bool NoTools, bool NoJsonSchema, bool NoUsageInStream, string? ReasoningTag)
{
    /// <summary>Whether any is declared.</summary>
    public bool Any => NoTools || NoJsonSchema || NoUsageInStream || ReasoningTag is not null;

    /// <summary>Reads the quirks from a connection's settings.</summary>
    /// <param name="settings">The settings.</param>
    /// <returns>The quirks.</returns>
    public static Quirks From(IReadOnlyDictionary<string, string> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        bool Flag(string name) => settings.TryGetValue($"Quirks:{name}", out var v) && bool.TryParse(v, out var b) && b;
        settings.TryGetValue("Quirks:ReasoningTag", out var tag);
        return new Quirks(Flag("NoTools"), Flag("NoJsonSchema"), Flag("NoUsageInStream"), string.IsNullOrWhiteSpace(tag) ? null : tag);
    }
}

/// <summary>Applies the declared differences of an endpoint (design 03, section 9). A reasoning tag's text is delivered as reasoning content and left
/// out of the answer, also when the tag is split across updates.</summary>
public sealed class QuirksChatClient(IChatClient inner, Quirks quirks) : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, Strip(options), cancellationToken);
        if (quirks.ReasoningTag is { } tag)
        {
            foreach (var message in response.Messages)
            {
                var splitter = new ReasoningSplitter(tag);
                var contents = new List<AIContent>();
                foreach (var content in message.Contents)
                {
                    if (content is TextContent text)
                    {
                        contents.AddRange(splitter.Push(text.Text));
                    }
                    else
                    {
                        contents.Add(content);
                    }
                }

                contents.AddRange(splitter.Flush());
                message.Contents = contents;
            }
        }

        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var splitter = quirks.ReasoningTag is { } tag ? new ReasoningSplitter(tag) : null;
        await foreach (var update in base.GetStreamingResponseAsync(messages, Strip(options), cancellationToken))
        {
            if (quirks.NoUsageInStream)
            {
                update.Contents = update.Contents.Where(c => c is not UsageContent).ToList();
            }

            if (splitter is not null)
            {
                update.Contents = update.Contents.SelectMany(c => c is TextContent text ? splitter.Push(text.Text) : [c]).ToList();
                if (update.FinishReason is not null)
                {
                    update.Contents = [.. update.Contents, .. splitter.Flush()];
                }
            }

            yield return update;
        }
    }

    private ChatOptions? Strip(ChatOptions? options)
    {
        if (options is null || (!quirks.NoTools && !quirks.NoJsonSchema))
        {
            return options;
        }

        var copy = options.Clone();
        if (quirks.NoTools)
        {
            copy.Tools = null;
            copy.ToolMode = null;
        }

        if (quirks.NoJsonSchema && copy.ResponseFormat is ChatResponseFormatJson { Schema: not null })
        {
            copy.ResponseFormat = ChatResponseFormat.Json;
        }

        return copy;
    }

    /// <summary>Splits text into answer and reasoning by a tag, across chunks.</summary>
    internal sealed class ReasoningSplitter(string tag)
    {
        private readonly string _open = $"<{tag}>";
        private readonly string _close = $"</{tag}>";
        private readonly StringBuilder _pending = new();
        private bool _inside;

        public IEnumerable<AIContent> Push(string text)
        {
            _pending.Append(text);
            var output = new List<AIContent>();
            while (true)
            {
                var buffer = _pending.ToString();
                var marker = _inside ? _close : _open;
                var at = buffer.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0)
                {
                    Emit(output, buffer[..at]);
                    _pending.Clear().Append(buffer[(at + marker.Length)..]);
                    _inside = !_inside;
                    continue;
                }

                // Keep a tail that could be the start of the marker; emit the rest.
                var keep = 0;
                for (var n = Math.Min(marker.Length - 1, buffer.Length); n > 0; n--)
                {
                    if (marker.StartsWith(buffer[^n..], StringComparison.Ordinal))
                    {
                        keep = n;
                        break;
                    }
                }

                Emit(output, buffer[..^keep]);
                _pending.Clear().Append(buffer[^keep..]);
                return output;
            }
        }

        public IEnumerable<AIContent> Flush()
        {
            var output = new List<AIContent>();
            Emit(output, _pending.ToString());
            _pending.Clear();
            return output;
        }

        private void Emit(List<AIContent> output, string text)
        {
            if (text.Length > 0)
            {
                output.Add(_inside ? new TextReasoningContent(text) : new TextContent(text));
            }
        }
    }
}

/// <summary>The package's outermost chat decorator.</summary>
internal sealed class OpenAIErrorMappingChatClient(IChatClient inner, ModelRef model, OpenAIModelProvider provider) : ErrorMappingChatClientBase(inner, model)
{
    protected override ModelException Map(Exception exception) => provider.Map(exception, Model);
}

/// <summary>The package's outermost embedding decorator.</summary>
internal sealed class OpenAIErrorMappingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, ModelRef model, OpenAIModelProvider provider)
    : ErrorMappingEmbeddingGeneratorBase(inner, model)
{
    protected override ModelException Map(Exception exception) => provider.Map(exception, Model);
}

/// <summary>The table that ships with the package: the vendor's published models.</summary>
internal static class OpenAIModels
{
    private const ModelCapabilities ChatAll = ModelCapabilities.Streaming | ModelCapabilities.Tools | ModelCapabilities.ParallelToolCalls
        | ModelCapabilities.StructuredOutput | ModelCapabilities.ImageInput | ModelCapabilities.PromptCaching;

    public static IReadOnlyList<ModelDescriptor> Table(string connection) =>
    [
        new(new ModelRef(connection, "gpt-4.1"), ModelKind.Chat, ChatAll | ModelCapabilities.FileInput, 1_047_576, 32_768, null, "o200k_base"),
        new(new ModelRef(connection, "gpt-4.1-mini"), ModelKind.Chat, ChatAll, 1_047_576, 32_768, null, "o200k_base"),
        new(new ModelRef(connection, "gpt-4o"), ModelKind.Chat, ChatAll, 128_000, 16_384, null, "o200k_base"),
        new(new ModelRef(connection, "gpt-4o-mini"), ModelKind.Chat, ChatAll, 128_000, 16_384, null, "o200k_base"),
        new(new ModelRef(connection, "o3"), ModelKind.Chat, ChatAll | ModelCapabilities.Reasoning, 200_000, 100_000, null, "o200k_base"),
        new(new ModelRef(connection, "o4-mini"), ModelKind.Chat, ChatAll | ModelCapabilities.Reasoning, 200_000, 100_000, null, "o200k_base"),
        new(new ModelRef(connection, "text-embedding-3-small"), ModelKind.Embedding, ModelCapabilities.None, 8191, null, 1536, "cl100k_base") { ShortenedDimensions = [256, 512, 1024] },
        new(new ModelRef(connection, "text-embedding-3-large"), ModelKind.Embedding, ModelCapabilities.None, 8191, null, 3072, "cl100k_base") { ShortenedDimensions = [256, 1024, 1536] },
    ];
}
