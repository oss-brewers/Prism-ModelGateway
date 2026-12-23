using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Testing;

/// <summary>A provider for the three kinds over scripted clients, with a catalogue that the test declares (GW-TST-1). A whole gateway can run on it.</summary>
public sealed class ScriptedModelProvider : IChatModelProvider, IEmbeddingModelProvider, IRerankModelProvider
{
    private readonly ConcurrentDictionary<string, ModelEntry> _models = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<ConnectionContext> _contexts = new();
    private int _creates;

    /// <summary>Creates a provider.</summary>
    /// <param name="id">Its identifier.</param>
    public ScriptedModelProvider(string id = "scripted") => Id = id;

    /// <inheritdoc />
    public string Id { get; }

    /// <inheritdoc />
    public IReadOnlySet<ModelKind> Kinds { get; } = new HashSet<ModelKind> { ModelKind.Chat, ModelKind.Embedding, ModelKind.Rerank };

    /// <inheritdoc />
    public ConnectionSchema Schema { get; set; } = new([], CredentialRequired: false, new Uri("https://scripted.invalid/"));

    /// <summary>The clock given to scripted clients that run on the system clock. The test host sets its fake clock.</summary>
    public TimeProvider? Time { get; set; }

    /// <summary>How many times a client was created, which only the client cache does.</summary>
    public int Creates => Volatile.Read(ref _creates);

    /// <summary>The contexts clients were created with.</summary>
    public IReadOnlyList<ConnectionContext> Contexts => _contexts.ToList();

    /// <summary>The result of <see cref="CheckAsync"/>; null for a successful check.</summary>
    public Func<ConnectionContext, CancellationToken, ValueTask<ConnectionCheck>>? Check { get; set; }

    /// <summary>The descriptions <see cref="DescribeAsync"/> returns, the provider's own source.</summary>
    public ConcurrentDictionary<string, ModelDescriptor> OwnDescriptions { get; } = new(StringComparer.Ordinal);

    /// <summary>How many times <see cref="DescribeAsync"/> was asked.</summary>
    public int DescribeCalls => Volatile.Read(ref _describeCalls);

    private int _describeCalls;

    /// <summary>Declares a chat model.</summary>
    /// <param name="model">The model's name.</param>
    /// <param name="client">Its scripted client; one is made when left out.</param>
    /// <param name="capabilities">What it can do.</param>
    /// <param name="contextWindow">Its context window.</param>
    /// <param name="tokenizerId">Its tokenizer.</param>
    /// <returns>The scripted client.</returns>
    public ScriptedChatClient AddChatModel(string model, ScriptedChatClient? client = null,
        ModelCapabilities capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools | ModelCapabilities.ParallelToolCalls | ModelCapabilities.StructuredOutput | ModelCapabilities.ImageInput,
        int? contextWindow = 128_000, string? tokenizerId = null)
    {
        client ??= new ScriptedChatClient();
        client.ModelId = model;
        if (Time is not null && ReferenceEquals(client.Time, TimeProvider.System))
        {
            client.Time = Time;
        }

        _models[model] = new ModelEntry(ModelKind.Chat, capabilities, contextWindow, null, tokenizerId) { Chat = client };
        return client;
    }

    /// <summary>Declares an embedding model.</summary>
    /// <param name="model">The model's name.</param>
    /// <param name="dimensions">Its dimensions.</param>
    /// <param name="generator">Its generator; a hash generator when left out.</param>
    /// <returns>The generator.</returns>
    public IEmbeddingGenerator<string, Embedding<float>> AddEmbeddingModel(string model, int dimensions = 384, IEmbeddingGenerator<string, Embedding<float>>? generator = null)
    {
        generator ??= new HashEmbeddingGenerator(dimensions);
        _models[model] = new ModelEntry(ModelKind.Embedding, ModelCapabilities.None, 8192, dimensions, null) { Embedding = generator };
        return generator;
    }

    /// <summary>Declares a reranking model.</summary>
    /// <param name="model">The model's name.</param>
    /// <param name="reranker">Its reranker; one is made when left out.</param>
    /// <returns>The reranker.</returns>
    public IReranker AddRerankModel(string model, IReranker? reranker = null)
    {
        reranker ??= new ScriptedReranker();
        _models[model] = new ModelEntry(ModelKind.Rerank, ModelCapabilities.None, 8192, null, null) { Reranker = reranker };
        return reranker;
    }

    /// <summary>The scripted client of a chat model.</summary>
    /// <param name="model">The model.</param>
    /// <returns>The client.</returns>
    public ScriptedChatClient ChatClient(string model) => _models[model].Chat as ScriptedChatClient
        ?? throw new InvalidOperationException($"The model '{model}' has no scripted chat client.");

    /// <summary>Replaces the chat client of a model, such as with a replay client.</summary>
    /// <param name="model">The model.</param>
    /// <param name="client">The client.</param>
    /// <param name="capabilities">What it can do.</param>
    public void SetChatClient(string model, IChatClient client, ModelCapabilities capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools)
    {
        _models[model] = new ModelEntry(ModelKind.Chat, capabilities, 128_000, null, null) { Chat = client };
    }

    /// <inheritdoc />
    public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) =>
        _models.Select(m => new ModelDescriptor(new ModelRef(connection, m.Key), m.Value.Kind, m.Value.Capabilities, m.Value.ContextWindow, 4096,
            m.Value.Dimensions, m.Value.TokenizerId)).ToList();

    /// <inheritdoc />
    public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Interlocked.Increment(ref _describeCalls);
        return ValueTask.FromResult(OwnDescriptions.TryGetValue(model, out var d) ? d with { Reference = new ModelRef(connection.Name, model) } : null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<string>>(_models.Keys.Concat(OwnDescriptions.Keys).Distinct().Order(StringComparer.Ordinal).ToList());

    /// <inheritdoc />
    public ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Check is not null ? Check(connection, ct) : ValueTask.FromResult(new ConnectionCheck
        {
            Connection = connection.Name, Reachable = true, Authenticated = true, ModelsFound = _models.Count, Duration = TimeSpan.Zero,
        });
    }

    /// <inheritdoc />
    public IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model) =>
        Created(connection, new NonDisposingChatClient(Entry(model).Chat ?? throw Missing(model)));

    /// <inheritdoc />
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model) =>
        Created(connection, new NonDisposingEmbeddingGenerator(Entry(model).Embedding ?? throw Missing(model)));

    /// <inheritdoc />
    public IReranker CreateReranker(ConnectionContext connection, ModelDescriptor model) =>
        Created(connection, Entry(model).Reranker ?? throw Missing(model));

    private T Created<T>(ConnectionContext connection, T client)
    {
        Interlocked.Increment(ref _creates);
        _contexts.Enqueue(connection);
        return client;
    }

    private ModelEntry Entry(ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return _models.TryGetValue(model.Reference.Model, out var entry) ? entry : throw Missing(model);
    }

    private static ModelRequestException Missing(ModelDescriptor model) =>
        new($"The scripted provider has no model '{model.Reference.Model}'.", model.Reference) { Detail = "model_not_found" };

    private sealed record ModelEntry(ModelKind Kind, ModelCapabilities Capabilities, int? ContextWindow, int? Dimensions, string? TokenizerId)
    {
        public IChatClient? Chat { get; init; }
        public IEmbeddingGenerator<string, Embedding<float>>? Embedding { get; init; }
        public IReranker? Reranker { get; init; }
    }

    /// <summary>The cache disposes what it evicts; the scripted client stays usable for the test. Like a provider package, it reports a broken
    /// stream (GW-RES-7): ended before its first update is unavailable, ended after it with no finish reason is a bad response.</summary>
    private sealed class NonDisposingChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var any = false;
            var finished = false;
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                any = true;
                finished |= update.FinishReason is not null;
                yield return update;
            }

            if (!any)
            {
                throw new ModelUnavailableException("The scripted stream ended before its first update.");
            }

            if (!finished)
            {
                throw new ModelResponseException("The scripted stream ended without a finish reason.");
            }
        }

#pragma warning disable CA2215 // Deliberate: the scripted client outlives the cache entry that wraps it.
        protected override void Dispose(bool disposing)
        {
        }
#pragma warning restore CA2215
    }

    private sealed class NonDisposingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner) : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
#pragma warning disable CA2215 // Deliberate: the scripted client outlives the cache entry that wraps it.
        protected override void Dispose(bool disposing)
        {
        }
#pragma warning restore CA2215
    }
}

/// <summary>How an <see cref="UnreachableModelProvider"/> fails.</summary>
public enum UnreachableFailure
{
    /// <summary>The credential is refused.</summary>
    Refused,

    /// <summary>No answer in time.</summary>
    TimedOut,

    /// <summary>The provider is down.</summary>
    Unavailable,

    /// <summary>The provider throttles, with a retry time.</summary>
    Throttled,
}

/// <summary>A provider whose every call fails as a named error (GW-TST-3).</summary>
public sealed class UnreachableModelProvider : IChatModelProvider, IEmbeddingModelProvider
{
    private int _calls;

    /// <summary>Creates the provider.</summary>
    /// <param name="failure">How it fails.</param>
    /// <param name="retryAfter">The retry time of a throttled failure.</param>
    /// <param name="id">Its identifier.</param>
    public UnreachableModelProvider(UnreachableFailure failure, TimeSpan? retryAfter = null, string id = "unreachable")
    {
        Failure = failure;
        RetryAfter = retryAfter ?? TimeSpan.FromSeconds(5);
        Id = id;
    }

    /// <summary>How it fails.</summary>
    public UnreachableFailure Failure { get; }

    /// <summary>The retry time of a throttled failure.</summary>
    public TimeSpan RetryAfter { get; }

    /// <summary>Calls that reached the provider.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <inheritdoc />
    public string Id { get; }

    /// <inheritdoc />
    public IReadOnlySet<ModelKind> Kinds { get; } = new HashSet<ModelKind> { ModelKind.Chat, ModelKind.Embedding };

    /// <inheritdoc />
    public ConnectionSchema Schema { get; } = new([], false, new Uri("https://unreachable.invalid/"));

    /// <summary>The exception of a failed call.</summary>
    /// <param name="model">The model.</param>
    /// <returns>The exception.</returns>
    public ModelException Exception(ModelRef? model = null) => Failure switch
    {
        UnreachableFailure.Refused => new ModelAuthenticationException("The provider refused the credential (status 401).", model),
        UnreachableFailure.TimedOut => new ModelTimeoutException("The provider did not answer in time (status 504).", model),
        UnreachableFailure.Throttled => new ModelThrottledException("The provider throttled the call (status 429).", model, RetryAfter),
        _ => new ModelUnavailableException("The provider is unavailable (status 503).", model),
    };

    /// <inheritdoc />
    public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) =>
    [
        new(new ModelRef(connection, "chat"), ModelKind.Chat, ModelCapabilities.Streaming | ModelCapabilities.Tools),
        new(new ModelRef(connection, "embed"), ModelKind.Embedding, ModelCapabilities.None, EmbeddingDimensions: 8),
    ];

    /// <inheritdoc />
    public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct) => ValueTask.FromResult<ModelDescriptor?>(null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct) => throw Exception();

    /// <inheritdoc />
    public ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var error = Exception();
        return ValueTask.FromResult(new ConnectionCheck
        {
            Connection = connection.Name,
            Reachable = Failure is UnreachableFailure.Refused or UnreachableFailure.Throttled,
            Authenticated = false,
            ErrorCode = error.Code,
            Detail = error.Message,
            Duration = TimeSpan.Zero,
        });
    }

    /// <inheritdoc />
    public IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model) => new FailingChatClient(this, model?.Reference);

    /// <inheritdoc />
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model) => new FailingGenerator(this, model?.Reference);

    private sealed class FailingChatClient(UnreachableModelProvider owner, ModelRef? model) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._calls);
            throw owner.Exception(model);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._calls);
            throw owner.Exception(model);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FailingGenerator(UnreachableModelProvider owner, ModelRef? model) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._calls);
            throw owner.Exception(model);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

/// <summary>An <see cref="IUsageSink"/> that keeps what it received, and can be told to fail or to stall (GW-TST-3).</summary>
public sealed class RecordingUsageSink : IUsageSink
{
    private readonly ConcurrentQueue<IReadOnlyList<UsageRecord>> _batches = new();
    private TaskCompletionSource? _stall;
    private int _attempts;

    /// <summary>Creates a sink.</summary>
    /// <param name="name">Its name.</param>
    public RecordingUsageSink(string name = "recording") => Name = name;

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>The batches received.</summary>
    public IReadOnlyList<IReadOnlyList<UsageRecord>> Batches => _batches.ToList();

    /// <summary>Every record received.</summary>
    public IReadOnlyList<UsageRecord> Records => _batches.SelectMany(b => b).ToList();

    /// <summary>Calls of <see cref="WriteAsync"/>, failed ones included.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>Thrown by every write while set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Makes every write wait until <see cref="Release"/>.</summary>
    public void Stall() => _stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends a stall.</summary>
    public void Release() => Interlocked.Exchange(ref _stall, null)?.TrySetResult();

    /// <inheritdoc />
    public async ValueTask WriteAsync(IReadOnlyList<UsageRecord> batch, CancellationToken ct)
    {
        Interlocked.Increment(ref _attempts);
        if (_stall is { } stall)
        {
            await stall.Task.WaitAsync(ct);
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        _batches.Enqueue(batch);
    }
}
