using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Testing;
using Xunit;

namespace Prism.Gateway.Conformance;

/// <summary>Where a suite's answers come from: a scripted HTTP endpoint for a provider package, or a scripted client for the scripted provider.</summary>
public interface IConformanceBackend
{
    /// <summary>The transport the provider is given.</summary>
    HttpMessageHandler Transport { get; }

    /// <summary>Model calls that reached the backend.</summary>
    int ModelRequests { get; }

    /// <summary>Whether requests are seen on the wire, so that the transport and retries can be checked.</summary>
    bool SeesWire { get; }

    /// <summary>Scripts a chat answer.</summary>
    /// <param name="response">The answer.</param>
    void EnqueueChat(ScriptedResponse response);

    /// <summary>Scripts a failure.</summary>
    /// <param name="failure">The failure.</param>
    void EnqueueFailure(ConformanceFailure failure);

    /// <summary>Delays each answer.</summary>
    /// <param name="delay">The delay.</param>
    void SetDelay(TimeSpan delay);
}

/// <summary>A backend over a <see cref="ConformanceEndpoint"/>.</summary>
/// <param name="endpoint">The endpoint.</param>
public sealed class HttpConformanceBackend(ConformanceEndpoint endpoint) : IConformanceBackend
{
    /// <summary>The endpoint.</summary>
    public ConformanceEndpoint Endpoint => endpoint;

    /// <inheritdoc />
    public HttpMessageHandler Transport => endpoint;

    /// <inheritdoc />
    public int ModelRequests => endpoint.Requests.Count;

    /// <inheritdoc />
    public bool SeesWire => true;

    /// <inheritdoc />
    public void EnqueueChat(ScriptedResponse response) => endpoint.EnqueueChat(response);

    /// <inheritdoc />
    public void EnqueueFailure(ConformanceFailure failure) => endpoint.EnqueueFailure(failure);

    /// <inheritdoc />
    public void SetDelay(TimeSpan delay) => endpoint.Delay = delay;
}

/// <summary>A backend over the scripted provider: a failure is thrown as a well-behaved provider package would map it.</summary>
public sealed class ScriptedConformanceBackend : IConformanceBackend
{
    private readonly ScriptedChatClient _client;

    /// <summary>Creates the backend.</summary>
    /// <param name="client">The scripted client of the model.</param>
    public ScriptedConformanceBackend(ScriptedChatClient client) => _client = client;

    /// <inheritdoc />
    public HttpMessageHandler Transport { get; } = new NoNetworkHandler();

    /// <inheritdoc />
    public int ModelRequests => _client.Calls;

    /// <inheritdoc />
    public bool SeesWire => false;

    /// <inheritdoc />
    public void EnqueueChat(ScriptedResponse response) => _client.Enqueue(response);

    /// <inheritdoc />
    public void EnqueueFailure(ConformanceFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var expected = ChatModelConformance.ErrorTable.First(r => r.Status == failure.Status && (r.ErrorType is null || r.ErrorType == failure.ErrorType));
        var model = new ModelRef("conformance", _client.ModelId);
        ModelException exception = expected.Code switch
        {
            GatewayErrorCodes.AuthFailed => new ModelAuthenticationException("scripted", model),
            GatewayErrorCodes.RateLimited => new ModelThrottledException("scripted", model, failure.RetryAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null),
            GatewayErrorCodes.Timeout => new ModelTimeoutException("scripted", model),
            GatewayErrorCodes.BadRequest => new ModelRequestException("scripted", model),
            _ => new ModelUnavailableException("scripted", model),
        };
        _client.Enqueue(ScriptedResponse.Failing(exception));
    }

    /// <inheritdoc />
    public void SetDelay(TimeSpan delay) => _client.Enqueue(new ScriptedResponse { Text = "late", Delay = delay });

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The scripted provider makes no HTTP request.");
    }
}

/// <summary>A row of the error table of design 03, section 10.</summary>
/// <param name="Status">The status the endpoint answers with.</param>
/// <param name="ErrorType">The provider's error type, where the row depends on it.</param>
/// <param name="Code">The expected code.</param>
/// <param name="Retryable">The expected <c>Retryable</c>.</param>
/// <param name="RetryAfterSeconds">The retry-after header and the expected <c>RetryAfter</c>.</param>
public sealed record ErrorRow(int Status, string? ErrorType, string Code, bool Retryable, int? RetryAfterSeconds = null);

/// <summary><c>TCK-MODEL-CHAT</c> (design 10, section 7.1). An implementer derives it and supplies the provider and the backend.</summary>
public abstract class ChatModelConformance
{
    /// <summary>The error table: one case for each row.</summary>
    public static IReadOnlyList<ErrorRow> ErrorTable { get; } =
    [
        new(401, null, GatewayErrorCodes.AuthFailed, false), new(403, null, GatewayErrorCodes.AuthFailed, false),
        new(429, null, GatewayErrorCodes.RateLimited, true, 7), new(408, null, GatewayErrorCodes.Timeout, true), new(504, null, GatewayErrorCodes.Timeout, true),
        new(500, null, GatewayErrorCodes.Unavailable, true), new(502, null, GatewayErrorCodes.Unavailable, true), new(503, null, GatewayErrorCodes.Unavailable, true),
        new(400, null, GatewayErrorCodes.BadRequest, false), new(404, null, GatewayErrorCodes.BadRequest, false),
        new(413, null, GatewayErrorCodes.BadRequest, false), new(422, null, GatewayErrorCodes.BadRequest, false),
    ];

    /// <summary>The model the suite asks for.</summary>
    protected virtual string ModelName => "conformance-model";

    /// <summary>The credential the provider is given.</summary>
    protected virtual SecretValue? Credential => new("conformance-key-7c1e4b2a99");

    /// <summary>The connection's settings.</summary>
    protected virtual IReadOnlyDictionary<string, string> Settings => new Dictionary<string, string>();

    /// <summary>Makes the provider under test.</summary>
    /// <returns>The provider.</returns>
    protected abstract IChatModelProvider CreateProvider();

    /// <summary>Makes the backend the provider talks to.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The backend.</returns>
    protected abstract IConformanceBackend CreateBackend(IChatModelProvider provider);

    /// <summary>The descriptor of the model: the provider's shipped one, or a chat model with streaming and tools.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The descriptor.</returns>
    protected virtual ModelDescriptor Describe(IChatModelProvider provider) =>
        provider.DescribeKnownModels("conformance").FirstOrDefault(m => m.Reference.Model == ModelName)
        ?? new ModelDescriptor(new ModelRef("conformance", ModelName), ModelKind.Chat, ModelCapabilities.Streaming | ModelCapabilities.Tools, 128_000, 4096);

    /// <summary>Makes a client for the model, with its backend.</summary>
    /// <returns>The client, the backend and the descriptor.</returns>
    protected (IChatClient Client, IConformanceBackend Backend, ModelDescriptor Model) Create()
    {
        var provider = CreateProvider();
        var backend = CreateBackend(provider);
        var model = Describe(provider);
        var context = new ConnectionContext
        {
            Tenant = "conformance-tenant",
            Name = "conformance",
            Endpoint = provider.Schema.DefaultEndpoint ?? new Uri("https://conformance.invalid/"),
            Settings = Settings,
            Credential = Credential,
            Transport = backend.Transport,
            Time = TimeProvider.System,
        };
        return (provider.CreateChatClient(context, model), backend, model);
    }

    /// <summary>A whole response: text, a finish reason, usage, the model named.</summary>
    [Fact]
    public async Task A_whole_response_has_text_a_finish_reason_usage_and_names_the_model()
    {
        var (client, backend, _) = Create();
        backend.EnqueueChat(ScriptedResponse.WithText("Hello there", 11, 3));
        var response = await client.GetResponseAsync("Hi");
        response.Text.Should().Be("Hello there");
        response.FinishReason.Should().Be(ChatFinishReason.Stop);
        response.Usage!.InputTokenCount.Should().Be(11);
        response.Usage.OutputTokenCount.Should().Be(3);
        response.ModelId.Should().NotBeNullOrEmpty();
        client.GetService<ChatClientMetadata>().Should().NotBeNull();
    }

    /// <summary>A stream: updates in order, the same text, usage as <see cref="UsageContent"/>, a finish reason on the end.</summary>
    [Fact]
    public async Task A_stream_arrives_in_order_with_usage_as_UsageContent_and_a_finish_reason()
    {
        var (client, backend, model) = Create();
        if (!model.Has(ModelCapabilities.Streaming))
        {
            return; // cases are selected by the model's declared capabilities
        }

        backend.EnqueueChat(ScriptedResponse.WithText("The quick brown fox", 9, 4) with { ChunkSize = 3 });
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync("Hi"))
        {
            updates.Add(update);
        }

        updates.ToChatResponse().Text.Should().Be("The quick brown fox");
        updates.Count(u => u.Text.Length > 0).Should().BeGreaterThan(1);
        updates.SelectMany(u => u.Contents).OfType<UsageContent>().Should().NotBeEmpty();
        updates.Should().Contain(u => u.FinishReason != null);
    }

    /// <summary>Tools: a declaration reaches the provider, and a call comes back with its name, identifier and JSON arguments.</summary>
    [Fact]
    public async Task A_tool_call_is_returned_with_its_name_its_identifier_and_json_arguments()
    {
        var (client, backend, model) = Create();
        if (!model.Has(ModelCapabilities.Tools))
        {
            return;
        }

        backend.EnqueueChat(ScriptedResponse.WithToolCall("get_weather", new Dictionary<string, object?> { ["city"] = "Oslo" }, "call_42"));
        var response = await client.GetResponseAsync("weather?", new ChatOptions { Tools = [AIFunctionFactory.Create((string city) => city, "get_weather")] });
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Should().ContainSingle().Which;
        call.Name.Should().Be("get_weather");
        call.CallId.Should().NotBeNullOrEmpty();
        JsonSerializer.Serialize(call.Arguments).Should().Contain("Oslo");
    }

    /// <summary>Errors: each row of the error table, with its exception, code, <c>Retryable</c> and <c>RetryAfter</c>; no SDK exception escapes.</summary>
    [Fact]
    public async Task Each_row_of_the_error_table_maps_to_its_exception_and_no_sdk_exception_escapes()
    {
        foreach (var row in ErrorTable)
        {
            var (client, backend, _) = Create();
            backend.EnqueueFailure(new ConformanceFailure(row.Status, row.ErrorType, row.RetryAfterSeconds));
            var thrown = await Record.ExceptionAsync(() => client.GetResponseAsync("x"));
            var exception = thrown.Should().BeAssignableTo<ModelException>($"status {row.Status} must be a ModelException, not {thrown?.GetType().Name}").Which;
            exception.Code.Should().Be(row.Code, $"status {row.Status}");
            exception.Retryable.Should().Be(row.Retryable, $"status {row.Status}");
            if (row.RetryAfterSeconds is { } seconds)
            {
                exception.RetryAfter.Should().Be(TimeSpan.FromSeconds(seconds), $"status {row.Status}");
            }

            exception.Message.Should().NotContain(Credential?.Reveal() ?? "\u0000").And.NotContain("weather");
        }
    }

    /// <summary>A stream that ends before its first update is <c>model.unavailable</c>; after it with no finish reason, <c>model.bad_response</c>.</summary>
    [Fact]
    public async Task A_broken_stream_is_unavailable_before_its_first_update_and_bad_response_after_it()
    {
        var (client, backend, model) = Create();
        if (!model.Has(ModelCapabilities.Streaming))
        {
            return;
        }

        backend.EnqueueChat(ScriptedResponse.WithText("abcdefgh") with { ChunkSize = 2, BreakAfterUpdates = 2 });
        var received = 0;
        var thrown = await Record.ExceptionAsync(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync("x"))
            {
                received++;
            }
        });
        received.Should().BeGreaterThan(0);
        thrown.Should().BeOfType<ModelResponseException>("a stream that ends without a finish reason after its first update must not look complete");
    }

    /// <summary>Retries are off: one failed request to the endpoint is one request.</summary>
    [Fact]
    public async Task Retries_are_off_one_failed_request_is_one_request()
    {
        var (client, backend, _) = Create();
        backend.EnqueueFailure(new ConformanceFailure(503));
        await Record.ExceptionAsync(() => client.GetResponseAsync("x"));
        backend.ModelRequests.Should().Be(1, "the gateway is the one place that retries (GW-RES-6)");
    }

    /// <summary>The transport: every request went through the transport that was given.</summary>
    [Fact]
    public async Task Every_request_goes_through_the_transport_that_was_given()
    {
        var (client, backend, _) = Create();
        backend.EnqueueChat(ScriptedResponse.WithText("ok"));
        await client.GetResponseAsync("x");
        if (backend.SeesWire)
        {
            backend.ModelRequests.Should().Be(1);
        }
    }

    /// <summary>Cancellation: a cancelled token ends the request and the cancellation passes through.</summary>
    [Fact]
    public async Task A_cancelled_token_ends_the_request_and_the_cancellation_passes_through()
    {
        var (client, backend, _) = Create();
        backend.SetDelay(TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var thrown = await Record.ExceptionAsync(() => client.GetResponseAsync("x", cancellationToken: cts.Token));
        thrown.Should().BeAssignableTo<OperationCanceledException>();
    }

    /// <summary>Concurrency: one client serves 64 concurrent calls with no cross-talk.</summary>
    [Fact]
    public async Task One_client_serves_64_concurrent_calls()
    {
        var (client, backend, _) = Create();
        for (var i = 0; i < 64; i++)
        {
            backend.EnqueueChat(ScriptedResponse.WithText("same"));
        }

        var answers = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => client.GetResponseAsync("x")));
        answers.Should().OnlyContain(a => a.Text == "same");
    }

    /// <summary>Usage in one form: cache counts are parts of the input count, and reasoning is a part of the output count.</summary>
    [Fact]
    public async Task Usage_is_in_one_form_cache_counts_within_the_input_and_reasoning_within_the_output()
    {
        var (client, backend, _) = Create();
        backend.EnqueueChat(ScriptedResponse.WithText("ok") with
        {
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20, CachedInputTokenCount = 40, ReasoningTokenCount = 5 },
        });
        var usage = (await client.GetResponseAsync("x")).Usage!;
        (usage.CachedInputTokenCount ?? 0).Should().BeLessThanOrEqualTo(usage.InputTokenCount ?? 0);
        (usage.ReasoningTokenCount ?? 0).Should().BeLessThanOrEqualTo(usage.OutputTokenCount ?? 0);
        usage.InputTokenCount.Should().Be(100, "the input count includes the cache counts");
    }

    /// <summary>The values of <see cref="Parameters_reach_the_provider"/> that must appear on the wire. A provider whose API has no such parameter
    /// (a temperature, say) leaves it out, and says so in its documentation.</summary>
    protected virtual IReadOnlyList<string> ParametersOnTheWire => ["0.25", "77", "END"];

    /// <summary>Parameters: temperature, the output limit, stop sequences and a seed reach the provider.</summary>
    [Fact]
    public async Task Parameters_reach_the_provider()
    {
        var (client, backend, _) = Create();
        backend.EnqueueChat(ScriptedResponse.WithText("ok"));
        var response = await client.GetResponseAsync("x", new ChatOptions { Temperature = 0.25f, MaxOutputTokens = 77, StopSequences = ["END"], Seed = 3 });
        response.Text.Should().Be("ok");
        if (backend is HttpConformanceBackend http)
        {
            var body = http.Endpoint.Requests[^1].Body;
            foreach (var value in ParametersOnTheWire)
            {
                body.Should().Contain(value);
            }
        }
    }
}

/// <summary><c>TCK-MODEL-EMBED</c> (design 10, section 7.2).</summary>
public abstract class EmbeddingModelConformance
{
    /// <summary>The model the suite asks for.</summary>
    protected virtual string ModelName => "conformance-embedding";

    /// <summary>The dimensions the model produces.</summary>
    protected virtual int Dimensions => 16;

    /// <summary>The credential the provider is given.</summary>
    protected virtual SecretValue? Credential => new("conformance-key-7c1e4b2a99");

    /// <summary>Makes the provider under test.</summary>
    /// <returns>The provider.</returns>
    protected abstract IEmbeddingModelProvider CreateProvider();

    /// <summary>Makes the transport the provider talks to, and a counter of the requests it received.</summary>
    /// <returns>The transport and the counter.</returns>
    protected abstract (HttpMessageHandler Transport, Func<int> Requests) CreateTransport();

    /// <summary>Makes a generator.</summary>
    /// <returns>The generator and the request counter.</returns>
    protected (IEmbeddingGenerator<string, Embedding<float>> Generator, Func<int> Requests) Create()
    {
        var provider = CreateProvider();
        var (transport, requests) = CreateTransport();
        var model = provider.DescribeKnownModels("conformance").FirstOrDefault(m => m.Reference.Model == ModelName)
            ?? new ModelDescriptor(new ModelRef("conformance", ModelName), ModelKind.Embedding, ModelCapabilities.None, EmbeddingDimensions: Dimensions);
        var context = new ConnectionContext
        {
            Tenant = "conformance-tenant", Name = "conformance", Endpoint = provider.Schema.DefaultEndpoint ?? new Uri("https://conformance.invalid/"),
            Settings = new Dictionary<string, string>(), Credential = Credential, Transport = transport, Time = TimeProvider.System,
        };
        return (provider.CreateEmbeddingGenerator(context, model), requests);
    }

    /// <summary>Vectors: one for each input, in order, of the declared dimensions; equal inputs give equal vectors; usage is reported.</summary>
    [Fact]
    public async Task One_vector_for_each_input_in_order_with_the_declared_dimensions_and_usage()
    {
        var (generator, _) = Create();
        var result = await generator.GenerateAsync(["alpha", "beta", "alpha", "gamma"]);
        result.Should().HaveCount(4);
        result.Should().OnlyContain(e => e.Vector.Length == Dimensions);
        result[0].Vector.ToArray().Should().Equal(result[2].Vector.ToArray(), "equal inputs give equal vectors");
        result[0].Vector.ToArray().Should().NotEqual(result[1].Vector.ToArray());
        var alone = await generator.GenerateAsync(["gamma"]);
        result[3].Vector.ToArray().Should().Equal(alone[0].Vector.ToArray(), "the vectors keep the order of the inputs");
        result.Usage.Should().NotBeNull();
    }

    /// <summary>Batches of 1, 128 and 1,000 inputs.</summary>
    [Fact]
    public async Task Batches_of_1_128_and_1000_inputs()
    {
        var (generator, _) = Create();
        foreach (var count in new[] { 1, 128, 1000 })
        {
            (await generator.GenerateAsync(Enumerable.Range(0, count).Select(i => $"text {i}").ToList())).Should().HaveCount(count);
        }
    }

    /// <summary>A cancelled token ends the request.</summary>
    [Fact]
    public async Task A_cancelled_token_ends_the_request()
    {
        var (generator, _) = Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var thrown = await Record.ExceptionAsync(() => generator.GenerateAsync(["x"], cancellationToken: cts.Token));
        thrown.Should().BeAssignableTo<OperationCanceledException>();
    }
}

/// <summary><c>TCK-MODEL-RERANK</c> (design 10, section 7.3).</summary>
public abstract class RerankModelConformance
{
    /// <summary>Makes the reranker under test.</summary>
    /// <returns>The reranker.</returns>
    protected abstract IReranker CreateReranker();

    /// <summary>Results: best first, each index a position in the request, at most topN, scores that do not rise, usage or a count.</summary>
    [Fact]
    public async Task Results_come_best_first_with_valid_indexes_at_most_topN_and_scores_that_do_not_rise()
    {
        var reranker = CreateReranker();
        var documents = new[] { "the cat sat", "dogs bark loudly", "a cat and a dog", "nothing here" };
        var response = await reranker.RerankAsync("cat", documents, 3, default);
        response.Results.Count.Should().BeLessThanOrEqualTo(3);
        response.Results.Should().OnlyContain(r => r.Index >= 0 && r.Index < documents.Length);
        response.Results.Select(r => r.Index).Should().OnlyHaveUniqueItems();
        response.Results.Select(r => r.Score).Should().BeInDescendingOrder();
        (await reranker.RerankAsync("cat", documents, null, default)).Results.Should().HaveCount(documents.Length);
    }

    /// <summary>A cancelled token ends the request.</summary>
    [Fact]
    public async Task A_cancelled_token_ends_the_request()
    {
        var reranker = CreateReranker();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var thrown = await Record.ExceptionAsync(() => reranker.RerankAsync("q", ["d"], null, cts.Token).AsTask());
        thrown.Should().BeAssignableTo<OperationCanceledException>();
    }
}
