using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Prism.Gateway;
using Prism.Gateway.Providers;

namespace ThirdPartyProvider;

/// <summary>A provider for "Echo", a fictitious API: POST /v1/echo with {"model","prompt"} answers {"text","input_tokens","output_tokens"}.
/// It follows the obligations of design 03, section 1: the framework's client, the error map, the transport it is given, no retries.</summary>
public sealed class EchoModelProvider : IChatModelProvider
{
    public string Id => "echo";

    public IReadOnlySet<ModelKind> Kinds { get; } = new HashSet<ModelKind> { ModelKind.Chat };

    public ConnectionSchema Schema { get; } = new([], CredentialRequired: true, new Uri("https://echo.invalid/"));

    public ProviderErrorMap ErrorMap { get; } = new("echo");

    public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) =>
        [new(new ModelRef(connection, "echo-1"), ModelKind.Chat, ModelCapabilities.None, 8192, 1024)];

    public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct) => ValueTask.FromResult<ModelDescriptor?>(null);

    public ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<string>>(["echo-1"]);

    public ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct) =>
        ProviderHttp.CheckAsync(connection, ErrorMap, async token => (await ListModelsAsync(connection, token)).Count, ct);

    public IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model) => new EchoChatClient(connection, model, this);

    private sealed class EchoChatClient(ConnectionContext connection, ModelDescriptor model, EchoModelProvider provider) : IChatClient
    {
        private readonly HttpClient _http = ProviderHttp.CreateClient(connection);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(connection.Endpoint, "v1/echo"))
                {
                    Content = JsonContent.Create(new { model = model.Reference.Model, prompt = messages.LastOrDefault()?.Text }),
                };
                request.Headers.Authorization = new("Bearer", connection.Credential?.Reveal());
                using var response = await _http.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw provider.ErrorMap.Map(new ProviderFailure((int)response.StatusCode, null, response.Headers), model.Reference);
                }

                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, body["text"]?.GetValue<string>()))
                {
                    ModelId = model.Reference.Model,
                    FinishReason = ChatFinishReason.Stop,
                    Usage = new UsageDetails { InputTokenCount = body["input_tokens"]?.GetValue<long>(), OutputTokenCount = body["output_tokens"]?.GetValue<long>() },
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not ModelException)
            {
                throw provider.ErrorMap.MapTransport(ex, model.Reference);
            }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var whole = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in whole.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("echo", connection.Endpoint, model.Reference.Model) : null;

        public void Dispose() => _http.Dispose();
    }
}
