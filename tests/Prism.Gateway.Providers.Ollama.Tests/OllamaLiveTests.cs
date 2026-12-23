using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Providers.Ollama;

namespace Prism.Gateway.Providers.Ollama.Tests;

/// <summary>The Ollama server the live suites run against: set <c>PRISM_GATEWAY_OLLAMA_ENDPOINT</c> (such as <c>http://localhost:11434/</c>) to a
/// server that has pulled the reference models; without it the suites are skipped (design 10, section 7; GW-PRV-10). The nightly job of the
/// pipeline starts the server in a container and pulls the models.</summary>
internal static class LiveOllama
{
    public const string Variable = "PRISM_GATEWAY_OLLAMA_ENDPOINT";

    /// <summary>The reference models, pinned by digest: a server with another build of a model fails the pin case, so that a change of
    /// model is a decision and not drift. Update both when the reference models move.</summary>
    public static readonly IReadOnlyDictionary<string, string> ReferenceModels = new Dictionary<string, string>
    {
        ["llama3.2:3b"] = "a80c4f17acd55265feec403c7aef86be0c25983ab279d83f3bcd3abbcb5b8b72",
        ["nomic-embed-text:latest"] = "0a109f422b47e3a30ba2b10eca18548e944e8a23073ee3f3e947efcf3c45e59f",
    };

    public static Uri? Endpoint => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value
        ? new Uri(value.EndsWith('/') ? value : value + "/")
        : null;

    public static Uri Require()
    {
        Assert.SkipUnless(Endpoint is not null, $"Set {Variable} to an Ollama server with the reference models to run the live suites.");
        return Endpoint!;
    }

    /// <summary>A transport that sends to the live server whatever endpoint the provider was given, and counts the requests.</summary>
    public sealed class Transport(Uri endpoint) : DelegatingHandler(new SocketsHttpHandler())
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var target = new UriBuilder(request.RequestUri!) { Scheme = endpoint.Scheme, Host = endpoint.Host, Port = endpoint.Port };
            request.RequestUri = target.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary><c>TCK-MODEL-EMBED</c> against the live server and <c>nomic-embed-text</c>: the kit's suite, unchanged.</summary>
[Trait("Category", "Conformance")]
public sealed class OllamaLiveEmbeddingConformance : EmbeddingModelConformance
{
    protected override string ModelName => "nomic-embed-text";
    protected override int Dimensions => 768;
    protected override SecretValue? Credential => null;
    protected override IEmbeddingModelProvider CreateProvider() => new OllamaModelProvider();

    protected override (HttpMessageHandler Transport, Func<int> Requests) CreateTransport()
    {
        var transport = new LiveOllama.Transport(LiveOllama.Require());
        return (transport, () => transport.Requests);
    }
}

/// <summary><c>TCK-MODEL-CHAT</c> against the live server and <c>llama3.2:3b</c>. The kit's chat suite scripts exact answers and failures, which a
/// real model cannot give, so these are its cases with what a live model can be held to: the shape of answers, streams, tool calls, usage and
/// parameters, the failures a server really returns, the transport, cancellation and concurrency. The broken-stream and error-table cases
/// stay with the scripted endpoint.</summary>
[Trait("Category", "Conformance")]
public sealed class OllamaLiveChatConformance
{
    private const string Model = "llama3.2:3b";

    private static async Task<(IChatClient Client, LiveOllama.Transport Transport, ModelDescriptor Model)> CreateAsync(string model = Model)
    {
        var endpoint = LiveOllama.Require();
        var transport = new LiveOllama.Transport(endpoint);
        var provider = new OllamaModelProvider();
        var context = new ConnectionContext
        {
            Tenant = "conformance-tenant", Name = "local", Endpoint = endpoint, Settings = new Dictionary<string, string>(),
            Transport = transport, Time = TimeProvider.System,
        };
        var descriptor = await provider.DescribeAsync(context, model, default)
            ?? new ModelDescriptor(new ModelRef("local", model), ModelKind.Chat, ModelCapabilities.Streaming);
        return (provider.CreateChatClient(context, descriptor), transport, descriptor);
    }

    private static ChatOptions Short(int tokens = 16) => new() { Temperature = 0, Seed = 7, MaxOutputTokens = tokens };

    [Fact]
    public async Task The_server_has_the_reference_models_at_their_pinned_digests()
    {
        var endpoint = LiveOllama.Require();
        using var http = new HttpClient { BaseAddress = endpoint };
        using var tags = await JsonDocument.ParseAsync(await http.GetStreamAsync(new Uri("api/tags", UriKind.Relative)));
        var found = tags.RootElement.GetProperty("models").EnumerateArray()
            .ToDictionary(m => m.GetProperty("name").GetString()!, m => m.GetProperty("digest").GetString()!);
        foreach (var (name, digest) in LiveOllama.ReferenceModels)
        {
            found.Should().ContainKey(name);
            found[name].Should().Be(digest, $"{name} is pinned by digest (GW-PRV-10)");
        }
    }

    [Fact]
    public async Task The_server_describes_the_model_as_a_chat_model_with_streaming_and_tools()
    {
        var (_, _, model) = await CreateAsync();
        model.Kind.Should().Be(ModelKind.Chat);
        model.Capabilities.Should().HaveFlag(ModelCapabilities.Streaming).And.HaveFlag(ModelCapabilities.Tools);
        model.ContextWindow.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_whole_response_has_text_a_finish_reason_usage_and_names_the_model()
    {
        var (client, _, _) = await CreateAsync();
        var response = await client.GetResponseAsync("Say hello in one word.", Short());
        response.Text.Should().NotBeNullOrWhiteSpace();
        response.FinishReason.Should().BeOneOf(ChatFinishReason.Stop, ChatFinishReason.Length);
        response.Usage!.InputTokenCount.Should().BeGreaterThan(0);
        response.Usage.OutputTokenCount.Should().BeGreaterThan(0);
        response.ModelId.Should().NotBeNullOrEmpty();
        client.GetService<ChatClientMetadata>().Should().NotBeNull();
    }

    [Fact]
    public async Task A_stream_arrives_in_order_with_usage_as_UsageContent_and_a_finish_reason()
    {
        var (client, _, _) = await CreateAsync();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync("Count from one to five in words.", Short(32)))
        {
            updates.Add(update);
        }

        updates.ToChatResponse().Text.Should().NotBeNullOrWhiteSpace();
        updates.Count(u => u.Text.Length > 0).Should().BeGreaterThan(1);
        updates.SelectMany(u => u.Contents).OfType<UsageContent>().Should().NotBeEmpty();
        updates.Should().Contain(u => u.FinishReason != null);
    }

    [Fact]
    public async Task A_tool_call_is_returned_with_its_name_its_identifier_and_json_arguments()
    {
        var (client, _, _) = await CreateAsync();
        var options = new ChatOptions
        {
            Temperature = 0, Seed = 7, MaxOutputTokens = 128,
            Tools = [AIFunctionFactory.Create((string city) => city, "get_weather", "Gets the current weather for a city.")],
        };
        var response = await client.GetResponseAsync("What is the weather in Oslo right now? Use the get_weather tool.", options);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Should().ContainSingle().Which;
        call.Name.Should().Be("get_weather");
        call.CallId.Should().NotBeNullOrEmpty();
        JsonSerializer.Serialize(call.Arguments).Should().Contain("Oslo");
    }

    [Fact]
    public async Task A_model_the_server_does_not_have_is_a_bad_request_and_is_sent_once()
    {
        var (client, transport, _) = await CreateAsync("prism-no-such-model:1b");
        var thrown = await Record.ExceptionAsync(() => client.GetResponseAsync("x", Short()));
        var exception = thrown.Should().BeAssignableTo<ModelException>($"not {thrown?.GetType().Name}").Which;
        exception.Code.Should().Be(GatewayErrorCodes.BadRequest);
        exception.Retryable.Should().BeFalse();
        transport.Requests.Should().Be(2, "one request to describe the model and one call: the provider does not retry (GW-RES-6)");
    }

    [Fact]
    public async Task Every_request_goes_through_the_transport_that_was_given()
    {
        var (client, transport, _) = await CreateAsync();
        var before = transport.Requests;
        await client.GetResponseAsync("Say yes.", Short(4));
        transport.Requests.Should().Be(before + 1);
    }

    [Fact]
    public async Task A_cancelled_token_ends_the_request_and_the_cancellation_passes_through()
    {
        var (client, _, _) = await CreateAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var thrown = await Record.ExceptionAsync(() => client.GetResponseAsync("Write a long story about the sea.", new ChatOptions { MaxOutputTokens = 2048 }, cts.Token));
        thrown.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task One_client_serves_64_concurrent_calls()
    {
        var (client, transport, _) = await CreateAsync();
        var before = transport.Requests;
        var answers = await Task.WhenAll(Enumerable.Range(0, 64).Select(i => client.GetResponseAsync($"Reply with the number {i}.", Short(4))));
        answers.Should().OnlyContain(a => a.Usage != null && a.Usage.OutputTokenCount > 0);
        transport.Requests.Should().Be(before + 64);
    }

    [Fact]
    public async Task Usage_is_in_one_form_cache_counts_within_the_input_and_reasoning_within_the_output()
    {
        var (client, _, _) = await CreateAsync();
        var usage = (await client.GetResponseAsync("Say hi.", Short(4))).Usage!;
        (usage.CachedInputTokenCount ?? 0).Should().BeLessThanOrEqualTo(usage.InputTokenCount ?? 0);
        (usage.ReasoningTokenCount ?? 0).Should().BeLessThanOrEqualTo(usage.OutputTokenCount ?? 0);
    }

    [Fact]
    public async Task Parameters_reach_the_model_the_output_limit_and_stop_sequences_hold()
    {
        var (client, _, _) = await CreateAsync();
        var limited = await client.GetResponseAsync("Write three sentences about rivers.", new ChatOptions { Temperature = 0.25f, Seed = 3, MaxOutputTokens = 5 });
        limited.Usage!.OutputTokenCount.Should().BeLessThanOrEqualTo(5);
        limited.FinishReason.Should().Be(ChatFinishReason.Length);

        var stopped = await client.GetResponseAsync("Count from 1 to 10 with digits, separated by spaces, and nothing else.",
            new ChatOptions { Temperature = 0, Seed = 3, MaxOutputTokens = 64, StopSequences = ["5"] });
        stopped.Text.Should().NotContain("6").And.NotContain("7");
    }
}
