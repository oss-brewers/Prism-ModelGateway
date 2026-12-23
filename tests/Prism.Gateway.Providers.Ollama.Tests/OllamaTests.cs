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
