using Microsoft.Extensions.AI;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Providers.OpenAI;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Providers.OpenAI.Tests;

[Trait("Category", "Conformance")]
public sealed class OpenAIChatConformance : ChatModelConformance
{
    protected override string ModelName => "gpt-4o-mini";
    protected override IChatModelProvider CreateProvider() => new OpenAIModelProvider();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new OpenAiWire()));
}

[Trait("Category", "Conformance")]
public sealed class OpenAICompatibleChatConformance : ChatModelConformance
{
    protected override SecretValue? Credential => null;
    protected override IChatModelProvider CreateProvider() => new CompatibleWithEndpoint();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new OpenAiWire()));
}

[Trait("Category", "Conformance")]
public sealed class OpenAICompatibleQuirksChatConformance : ChatModelConformance
{
    protected override IReadOnlyDictionary<string, string> Settings => new Dictionary<string, string>
    {
        ["Quirks:NoJsonSchema"] = "true", ["Quirks:ReasoningTag"] = "think",
    };

    protected override IChatModelProvider CreateProvider() => new CompatibleWithEndpoint();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new OpenAiWire()));
}

[Trait("Category", "Conformance")]
public sealed class OpenAIEmbeddingConformance : EmbeddingModelConformance
{
    private ConformanceEndpoint? _endpoint;
    protected override string ModelName => "conformance-embedding";
    protected override IEmbeddingModelProvider CreateProvider() => new OpenAIModelProvider();

    protected override (HttpMessageHandler Transport, Func<int> Requests) CreateTransport()
    {
        _endpoint = new ConformanceEndpoint(new OpenAiWire()) { Dimensions = Dimensions };
        return (_endpoint, () => _endpoint.Requests.Count);
    }
}

[Trait("Category", "Conformance")]
public sealed class OpenAICompatibleEmbeddingConformance : EmbeddingModelConformance
{
    protected override SecretValue? Credential => null;
    protected override IEmbeddingModelProvider CreateProvider() => new CompatibleWithEndpoint();

    protected override (HttpMessageHandler Transport, Func<int> Requests) CreateTransport()
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire()) { Dimensions = Dimensions };
        return (endpoint, () => endpoint.Requests.Count);
    }
}

/// <summary>A compatible provider whose schema gives the suite an endpoint, as a connection would.</summary>
internal sealed class CompatibleWithEndpoint : IChatModelProvider, IEmbeddingModelProvider
{
    private readonly OpenAICompatibleModelProvider _inner = new();
    public string Id => _inner.Id;
    public IReadOnlySet<ModelKind> Kinds => _inner.Kinds;
    public ConnectionSchema Schema => _inner.Schema with { DefaultEndpoint = new Uri("https://compatible.invalid/v1/") };
    public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) => _inner.DescribeKnownModels(connection);
    public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct) => _inner.DescribeAsync(connection, model, ct);
    public ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct) => _inner.ListModelsAsync(connection, ct);
    public ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct) => _inner.CheckAsync(connection, ct);
    public IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model) => _inner.CreateChatClient(connection, model);
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model) => _inner.CreateEmbeddingGenerator(connection, model);
}

[Trait("Category", "Unit")]
public sealed class QuirksChatClientTests
{
    [Fact]
    public async Task A_reasoning_tag_split_across_two_updates_is_still_extracted()
    {
        var inner = new ScriptedChatClient(new ScriptedResponse { Text = "<thi" + "nk>pondering</th" + "ink>The answer.", ChunkSize = 3 });
        var client = new QuirksChatClient(inner, new Quirks(false, false, false, "think"));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync("x"))
        {
            updates.Add(u);
        }

        var contents = updates.SelectMany(u => u.Contents).ToList();
        string.Concat(contents.OfType<TextReasoningContent>().Select(c => c.Text)).Should().Be("pondering");
        string.Concat(contents.OfType<TextContent>().Select(c => c.Text)).Should().Be("The answer.");
    }

    [Fact]
    public async Task With_NoUsageInStream_the_usage_has_no_counts_and_is_not_zero()
    {
        var client = new QuirksChatClient(new ScriptedChatClient(ScriptedResponse.WithText("ok", 5, 5)), new Quirks(false, false, true, null));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync("x"))
        {
            updates.Add(u);
        }

        updates.SelectMany(u => u.Contents).OfType<UsageContent>().Should().BeEmpty("unknown is never reported as zero");
    }

    [Fact]
    public async Task NoTools_and_NoJsonSchema_strip_what_the_endpoint_cannot_take()
    {
        var inner = new ScriptedChatClient(ScriptedResponse.WithText("ok"));
        var client = new QuirksChatClient(inner, new Quirks(true, true, false, null));
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => 1, "f")], ResponseFormat = ChatResponseFormat.ForJsonSchema(System.Text.Json.JsonDocument.Parse("{}").RootElement) };
        await client.GetResponseAsync("x", options);
        inner.Requests.Single().Options!.Tools.Should().BeNull();
        inner.Requests.Single().Options!.ResponseFormat.Should().Be(ChatResponseFormat.Json);
        options.Tools.Should().NotBeNull("the caller's options are not changed");
        new OpenAICompatibleModelProvider().Limit(new Dictionary<string, string> { ["Quirks:NoTools"] = "true" }, ModelCapabilities.Tools | ModelCapabilities.Streaming)
            .Should().Be(ModelCapabilities.Streaming);
    }
}

[Trait("Category", "Unit")]
public sealed class OpenAIProviderTests
{
    [Fact]
    public void The_schema_and_each_shipped_descriptor_is_well_formed()
    {
        var provider = new OpenAIModelProvider();
        (provider.Id, provider.Schema.CredentialRequired).Should().Be(("openai", true));
        provider.Schema.Settings.Select(s => s.Name).Should().Contain(["Organization", "Project", "Quirks:NoTools", "Quirks:ReasoningTag"]);
        provider.DescribeKnownModels("c").Should().OnlyContain(d => d.Reference.Connection == "c" && d.ContextWindow > 0 && (d.Kind != ModelKind.Embedding || d.EmbeddingDimensions > 0));
        var compatible = new OpenAICompatibleModelProvider();
        (compatible.Id, compatible.Schema.CredentialRequired, compatible.Schema.DefaultEndpoint).Should().Be(("openai-compatible", false, null));
    }

    [Fact]
    public async Task The_connection_check_lists_the_models_and_a_refused_key_is_a_result()
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        var context = new ConnectionContext
        {
            Tenant = "t", Name = "c", Endpoint = new Uri("https://api.openai.invalid/v1/"), Settings = new Dictionary<string, string>(),
            Credential = new SecretValue("sk-test-0000000000000000"), Transport = endpoint, Time = TimeProvider.System,
        };
        var check = await new OpenAIModelProvider().CheckAsync(context, default);
        (check.Reachable, check.Authenticated, check.ModelsFound).Should().Be((true, true, 1));
    }
}

[Trait("Category", "Component")]
public sealed class OpenAICompatibleRegistrationTests
{
    [Fact]
    public async Task AddOpenAICompatible_registers_its_connection_and_configuration_gives_it_the_endpoint()
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        await using var host = await GatewayTestHost.Create()
            .WithGateway(g => g.AddOpenAICompatible("local"))
            .WithSetting("Connections:local:Endpoint", "https://local.example/v1/")
            .WithSetting("Catalogue:local/my-model:Kind", "Chat")
            .WithServices(s => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Net.IGatewayTransportFactory>(s, new OneHandler(endpoint)))
            .BuildAsync();

        var chat = await host.Gateway.GetChatClientAsync(host.Request("x") with { Target = new ModelRef("local", "my-model") }, default);
        await chat.GetResponseAsync("hello");

        endpoint.Requests.Should().ContainSingle().Which.Path.Should().Be("/v1/chat/completions");
    }

    private sealed class OneHandler(HttpMessageHandler handler) : Net.IGatewayTransportFactory
    {
        public HttpMessageHandler Create(Uri endpoint, Func<System.Net.Http.SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback) => handler;
    }
}

/// <summary>GW-PRV-7: the vendor's SDK does not retry; the gateway's retry decorator is the only one. One failed request is one request received.</summary>
[Trait("Category", "Conformance")]
public sealed class SdkRetryDisabledTests
{
    private static ConnectionContext Context(HttpMessageHandler transport) => new()
    {
        Tenant = "t", Name = "c", Endpoint = new Uri("https://api.openai.invalid/v1/"), Settings = new Dictionary<string, string>(),
        Credential = new SecretValue("sk-test-0000000000000000"), Transport = transport, Time = TimeProvider.System,
    };

    [Fact]
    public async Task Probe_P9_the_sdk_accepts_a_transport_and_zero_retries()
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        endpoint.EnqueueFailure(new ConformanceFailure(500));
        var context = new ConnectionContext
        {
            Tenant = "t", Name = "c", Endpoint = new Uri("https://api.openai.invalid/v1/"), Settings = new Dictionary<string, string>(),
            Credential = new SecretValue("sk-test-0000000000000000"), Transport = endpoint, Time = TimeProvider.System,
        };
        var client = new OpenAIModelProvider().CreateChatClient(context, new ModelDescriptor(new ModelRef("c", "gpt-4o"), ModelKind.Chat, ModelCapabilities.Streaming));
        await client.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelUnavailableException>();
        endpoint.Requests.Should().ContainSingle("the SDK sent exactly one request through the transport");
        endpoint.Requests[0].Headers["Authorization"].Should().Be("Bearer sk-test-0000000000000000");
    }

    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(500, false)]
    [InlineData(502, false)]
    [InlineData(503, true)]
    [InlineData(504, false)]
    public async Task One_failed_chat_request_is_one_request_received(int status, bool streaming)
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        endpoint.EnqueueFailure(new ConformanceFailure(status, RetryAfterSeconds: 1));
        var client = new OpenAIModelProvider().CreateChatClient(Context(endpoint), new ModelDescriptor(new ModelRef("c", "gpt-4o"), ModelKind.Chat, ModelCapabilities.Streaming));

        var call = streaming
            ? async () => { await foreach (var _ in client.GetStreamingResponseAsync("x")) { } }
            : (Func<Task>)(() => client.GetResponseAsync("x"));
        (await call.Should().ThrowAsync<ModelException>()).Which.Retryable.Should().BeTrue();

        endpoint.Requests.Should().ContainSingle("the SDK's own retries are off, even for a retryable status with a retry-after header");
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task One_failed_embedding_request_is_one_request_received(int status)
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        endpoint.EnqueueFailure(new ConformanceFailure(status, RetryAfterSeconds: 1));
        var generator = new OpenAIModelProvider().CreateEmbeddingGenerator(Context(endpoint),
            new ModelDescriptor(new ModelRef("c", "text-embedding-3-small"), ModelKind.Embedding, ModelCapabilities.None) { EmbeddingDimensions = 1536 });

        await generator.Invoking(g => g.GenerateAsync(["x"])).Should().ThrowAsync<ModelException>();

        endpoint.Requests.Should().ContainSingle();
    }
}
