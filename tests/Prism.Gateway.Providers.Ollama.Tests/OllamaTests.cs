using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Providers.Ollama;

namespace Prism.Gateway.Providers.Ollama.Tests;

[Trait("Category", "Conformance")]
public sealed class OllamaChatConformance : ChatModelConformance
{
    protected override string ModelName => "llama3.2:3b";
    protected override SecretValue? Credential => null;
    protected override IChatModelProvider CreateProvider() => new OllamaModelProvider();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new OllamaWire()));
}

[Trait("Category", "Conformance")]
public sealed class OllamaEmbeddingConformance : EmbeddingModelConformance
{
    protected override string ModelName => "nomic-embed-text";
    protected override SecretValue? Credential => null;
    protected override IEmbeddingModelProvider CreateProvider() => new OllamaModelProvider();

    protected override (HttpMessageHandler Transport, Func<int> Requests) CreateTransport()
    {
        var endpoint = new ConformanceEndpoint(new OllamaWire()) { Dimensions = Dimensions };
        return (endpoint, () => endpoint.Requests.Count);
    }
}

[Trait("Category", "Unit")]
public sealed class OllamaProviderTests
{
    private static ConnectionContext Context(HttpMessageHandler transport) => new()
    {
        Tenant = "t", Name = "local", Endpoint = new Uri("http://localhost:11434/"), Settings = new Dictionary<string, string>(),
        Transport = transport, Time = TimeProvider.System,
    };

    [Fact]
    public async Task The_servers_description_becomes_a_descriptor()
    {
        var descriptor = await new OllamaModelProvider().DescribeAsync(Context(new ConformanceEndpoint(new OllamaWire())), "llama3.2:3b", default);
        descriptor!.Kind.Should().Be(ModelKind.Chat);
        descriptor.ContextWindow.Should().Be(131072);
        descriptor.Capabilities.Should().HaveFlag(ModelCapabilities.Tools);
        var embedding = OllamaModelProvider.ToDescriptor(new ModelRef("c", "e"), JsonDocument.Parse("""{"capabilities":["embedding"],"model_info":{"bert.embedding_length":768,"bert.context_length":2048}}""").RootElement);
        (embedding.Kind, embedding.EmbeddingDimensions).Should().Be((ModelKind.Embedding, 768));
    }

    [Fact]
    public void A_plain_endpoint_needs_the_connection_setting_and_no_credential_is_required()
    {
        var provider = new OllamaModelProvider();
        provider.Schema.DefaultEndpoint!.Scheme.Should().Be("http");
        provider.Schema.CredentialRequired.Should().BeFalse();
        provider.Schema.Settings.Select(s => s.Name).Should().Equal("KeepAlive", "NumCtx");
    }

    [Fact]
    public async Task A_model_the_server_does_not_have_is_bad_request_with_model_not_found()
    {
        var endpoint = new ConformanceEndpoint(new OllamaWire());
        endpoint.EnqueueFailure(new ConformanceFailure(404, "model 'ghost' not found"));
        var client = new OllamaModelProvider().CreateChatClient(Context(endpoint), new ModelDescriptor(new ModelRef("local", "ghost"), ModelKind.Chat, ModelCapabilities.Streaming));
        var thrown = (await client.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelRequestException>()).Which;
        thrown.Detail.Should().Be("model_not_found");
    }
}

/// <summary>GW-PRV-7: the client does not retry; the gateway's retry decorator is the only one. One failed request is one request received.</summary>
[Trait("Category", "Conformance")]
public sealed class SdkRetryDisabledTests
{
    private static ConnectionContext Context(HttpMessageHandler transport) => new()
    {
        Tenant = "t", Name = "local", Endpoint = new Uri("http://localhost:11434/"), Settings = new Dictionary<string, string>(),
        Transport = transport, Time = TimeProvider.System,
    };

    [Theory]
    [InlineData(429, false)]
    [InlineData(500, false)]
    [InlineData(503, true)]
    [InlineData(502, true)]
    public async Task One_failed_chat_request_is_one_request_received(int status, bool streaming)
    {
        var endpoint = new ConformanceEndpoint(new OllamaWire());
        endpoint.EnqueueFailure(new ConformanceFailure(status, RetryAfterSeconds: 1));
        var client = new OllamaModelProvider().CreateChatClient(Context(endpoint), new ModelDescriptor(new ModelRef("local", "llama3.2:3b"), ModelKind.Chat, ModelCapabilities.Streaming));

        var call = streaming
            ? async () => { await foreach (var _ in client.GetStreamingResponseAsync("x")) { } }
            : (Func<Task>)(() => client.GetResponseAsync("x"));
        (await call.Should().ThrowAsync<ModelException>()).Which.Retryable.Should().BeTrue();

        endpoint.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task One_failed_embedding_request_is_one_request_received(int status)
    {
        var endpoint = new ConformanceEndpoint(new OllamaWire());
        endpoint.EnqueueFailure(new ConformanceFailure(status));
        var generator = new OllamaModelProvider().CreateEmbeddingGenerator(Context(endpoint),
            new ModelDescriptor(new ModelRef("local", "nomic-embed-text"), ModelKind.Embedding, ModelCapabilities.None) { EmbeddingDimensions = 768 });

        await generator.Invoking(g => g.GenerateAsync(["x"])).Should().ThrowAsync<ModelException>();

        endpoint.Requests.Should().ContainSingle();
    }
}

/// <summary>The model list, the server's description of a model, the connection check, the error table and the connection's settings.</summary>
[Trait("Category", "Unit")]
public sealed class OllamaServerApiTests
{
    private static ConnectionContext Context(HttpMessageHandler transport, IReadOnlyDictionary<string, string>? settings = null) => new()
    {
        Tenant = "t", Name = "local", Endpoint = new Uri("http://localhost:11434/"), Settings = settings ?? new Dictionary<string, string>(),
        Transport = transport, Time = TimeProvider.System,
    };

    /// <summary>Answers every request with a status, or throws.</summary>
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public static Stub Status(HttpStatusCode status) => new(_ => new HttpResponseMessage(status) { Content = new StringContent("""{"error":"x"}""") });

        public static Stub Throws(Exception exception) => new(_ => throw exception);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    [Fact]
    public async Task The_model_list_and_the_connection_check_read_the_servers_tags()
    {
        var provider = new OllamaModelProvider();
        var context = Context(new ConformanceEndpoint(new OllamaWire()));

        (await provider.ListModelsAsync(context, default)).Should().Equal("llama3.2:3b");
        var check = await provider.CheckAsync(context, default);
        (check.Connection, check.Reachable, check.Authenticated, check.ModelsFound).Should().Be(("local", true, true, 1));
        provider.Id.Should().Be("ollama");
        provider.DescribeKnownModels("local").Should().BeEmpty("the server describes its own models");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(ModelAuthenticationException))]
    [InlineData(HttpStatusCode.ServiceUnavailable, typeof(ModelUnavailableException))]
    public async Task A_failed_model_list_is_mapped_and_the_check_reports_it(HttpStatusCode status, Type exception)
    {
        var provider = new OllamaModelProvider();

        (await provider.Invoking(p => p.ListModelsAsync(Context(Stub.Status(status)), default).AsTask()).Should().ThrowAsync<ModelException>()).Which.Should().BeOfType(exception);
        var check = await provider.CheckAsync(Context(Stub.Status(status)), default);
        check.ErrorCode.Should().NotBeNull();
    }

    [Fact]
    public async Task An_unreachable_server_is_unavailable_and_an_unreadable_answer_is_a_bad_response()
    {
        var provider = new OllamaModelProvider();

        await provider.Invoking(p => p.ListModelsAsync(Context(Stub.Throws(new HttpRequestException("connection refused"))), default).AsTask())
            .Should().ThrowAsync<ModelUnavailableException>();
        await provider.Invoking(p => p.ListModelsAsync(Context(new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })), default).AsTask())
            .Should().ThrowAsync<ModelResponseException>();
        (await provider.CheckAsync(Context(Stub.Throws(new HttpRequestException("connection refused"))), default)).Reachable.Should().BeFalse();
    }

    [Fact]
    public async Task A_description_is_null_for_a_model_the_server_lacks_and_a_failure_is_mapped()
    {
        var provider = new OllamaModelProvider();

        (await provider.DescribeAsync(Context(Stub.Status(HttpStatusCode.NotFound)), "ghost", default)).Should().BeNull();
        await provider.Invoking(p => p.DescribeAsync(Context(Stub.Status(HttpStatusCode.InternalServerError)), "m", default).AsTask()).Should().ThrowAsync<ModelUnavailableException>();
        await provider.Invoking(p => p.DescribeAsync(Context(Stub.Throws(new IOException("reset"))), "m", default).AsTask()).Should().ThrowAsync<ModelUnavailableException>();
    }

    [Fact]
    public void Vision_and_thinking_become_capabilities_and_an_embedding_model_has_its_size()
    {
        var chat = OllamaModelProvider.ToDescriptor(new ModelRef("c", "m"),
            JsonDocument.Parse("""{"capabilities":["completion","vision","thinking"],"model_info":{"x.context_length":8192}}""").RootElement);
        chat.Capabilities.Should().HaveFlag(ModelCapabilities.ImageInput).And.HaveFlag(ModelCapabilities.Reasoning).And.HaveFlag(ModelCapabilities.Streaming);
        (chat.Kind, chat.ContextWindow, chat.EmbeddingDimensions).Should().Be((ModelKind.Chat, 8192, null));

        var bare = OllamaModelProvider.ToDescriptor(new ModelRef("c", "m"), JsonDocument.Parse("{}").RootElement);
        (bare.Kind, bare.ContextWindow).Should().Be((ModelKind.Chat, null));
    }

    public static TheoryData<string, Type, string?> Messages => new()
    {
        { "model 'ghost' not found, try pulling it first", typeof(ModelRequestException), "model_not_found" },
        { "Response status code does not indicate success: 503 (Service Unavailable).", typeof(ModelUnavailableException), null },
        { "Response status code does not indicate success: 401 (Unauthorized).", typeof(ModelAuthenticationException), null },
        { "Response status code does not indicate success: 404 (Not Found).", typeof(ModelRequestException), "model_not_found" },
        { "Response status code does not indicate success: 429 (Too Many Requests).", typeof(ModelThrottledException), null },
        { "something else entirely", typeof(ModelUnavailableException), null },
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public void An_exception_of_the_client_library_is_mapped_by_its_status_or_its_message(string message, Type exception, string? detail)
    {
        var mapped = new OllamaModelProvider().Map(new InvalidOperationException(message), new ModelRef("local", "m"));

        mapped.Should().BeOfType(exception);
        mapped.Detail.Should().Be(detail);
        new OllamaModelProvider().Map(new HttpRequestException("busy", null, HttpStatusCode.BadGateway), null).Should().BeOfType<ModelUnavailableException>();
    }

    [Fact]
    public async Task KeepAlive_and_NumCtx_reach_the_server_and_without_them_the_options_pass_unchanged()
    {
        var endpoint = new ConformanceEndpoint(new OllamaWire());
        var descriptor = new ModelDescriptor(new ModelRef("local", "llama3.2:3b"), ModelKind.Chat, ModelCapabilities.Streaming);
        var client = new OllamaModelProvider().CreateChatClient(Context(endpoint, new Dictionary<string, string> { ["KeepAlive"] = "10m", ["NumCtx"] = "4096" }), descriptor);
        await client.GetResponseAsync("x");
        await foreach (var _ in client.GetStreamingResponseAsync("x"))
        {
        }

        endpoint.Requests.Should().HaveCount(2);
        endpoint.Requests.Should().OnlyContain(r => r.Body.Contains("10m", StringComparison.Ordinal) && r.Body.Contains("4096", StringComparison.Ordinal));

        var plain = new ConformanceEndpoint(new OllamaWire());
        await new OllamaModelProvider().CreateChatClient(Context(plain), descriptor).GetResponseAsync("x", new ChatOptions { Temperature = 0.5f });
        plain.Requests.Single().Body.Should().NotContain("keep_alive").And.NotContain("num_ctx");
    }

    [Fact]
    public void AddOllama_registers_the_provider_and_its_connection()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        new PrismGatewayBuilder(services).AddOllama("local-llm");

        services.Should().Contain(d => d.ServiceType == typeof(DefaultConnectionRegistration)
            && ((DefaultConnectionRegistration)d.ImplementationInstance!).Name == "local-llm" && ((DefaultConnectionRegistration)d.ImplementationInstance!).Provider == "ollama");
    }
}
