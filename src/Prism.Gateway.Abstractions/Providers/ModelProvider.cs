using Microsoft.Extensions.AI;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Providers;

/// <summary>A package that can make a client for a model on a connection (design 03, section 1).</summary>
public interface IModelProvider
{
    /// <summary>Lower case and stable: <c>anthropic</c>, <c>openai</c>, <c>ollama</c>.</summary>
    string Id { get; }

    /// <summary>The kinds of model it can serve.</summary>
    IReadOnlySet<ModelKind> Kinds { get; }

    /// <summary>The settings a connection of this provider accepts.</summary>
    ConnectionSchema Schema { get; }

    /// <summary>The table that ships with the package.</summary>
    /// <param name="connection">The connection's name, for the references of the descriptors.</param>
    /// <returns>The descriptors of the vendor's published models.</returns>
    IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection);

    /// <summary>The provider's own description of a model, or null.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="model">The model.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The descriptor, or null.</returns>
    ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct);

    /// <summary>The models the provider lists (GW-CAT-5).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Model names.</returns>
    ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct);

    /// <summary>The cheapest authenticated request: no prompt, no tokens (GW-PRV-8).</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The result. A failure of the provider is a result.</returns>
    ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct);
}

/// <summary>A provider of chat models.</summary>
public interface IChatModelProvider : IModelProvider
{
    /// <summary>Makes the provider's client, under the package's error-mapping decorator. Called by the client cache alone.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="model">The model.</param>
    /// <returns>The client.</returns>
    IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model);
}

/// <summary>A provider of embedding models.</summary>
public interface IEmbeddingModelProvider : IModelProvider
{
    /// <summary>Makes the provider's generator, under the package's error mapping. Called by the client cache alone.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="model">The model.</param>
    /// <returns>The generator.</returns>
    IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ConnectionContext connection, ModelDescriptor model);
}

/// <summary>A provider of reranking models.</summary>
public interface IRerankModelProvider : IModelProvider
{
    /// <summary>Makes the provider's reranker. Called by the client cache alone.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="model">The model.</param>
    /// <returns>The reranker.</returns>
    IReranker CreateReranker(ConnectionContext connection, ModelDescriptor model);
}

/// <summary>Everything a provider needs to make a client for one tenant on one connection.</summary>
public sealed record ConnectionContext
{
    /// <summary>The tenant.</summary>
    public required string Tenant { get; init; }

    /// <summary>The connection's name.</summary>
    public required string Name { get; init; }

    /// <summary>The provider's default where the connection names none.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>The connection's settings, with the schema's defaults.</summary>
    public required IReadOnlyDictionary<string, string> Settings { get; init; }

    /// <summary>Null for a provider that needs none, such as a local Ollama.</summary>
    public SecretValue? Credential { get; init; }

    /// <summary>The gateway's shared handler for the endpoint. Every request goes through it.</summary>
    public required HttpMessageHandler Transport { get; init; }

    /// <summary>The host's clock.</summary>
    public required TimeProvider Time { get; init; }

    /// <summary>Reads a setting, or the given default.</summary>
    /// <param name="name">The setting.</param>
    /// <param name="defaultValue">The default.</param>
    /// <returns>The value.</returns>
    public string? GetSetting(string name, string? defaultValue = null) =>
        Settings.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : defaultValue;
}

/// <summary>The settings a connection of a provider accepts.</summary>
/// <param name="Settings">The settings.</param>
/// <param name="CredentialRequired">Whether a credential must be named.</param>
/// <param name="DefaultEndpoint">The provider's default endpoint, or null when a connection must name one.</param>
public sealed record ConnectionSchema(IReadOnlyList<ConnectionSetting> Settings, bool CredentialRequired, Uri? DefaultEndpoint);

/// <summary>One setting of a connection schema.</summary>
/// <param name="Name">The name. Nested settings use a colon, such as <c>Quirks:NoTools</c>.</param>
/// <param name="Description">What it does.</param>
/// <param name="Required">Whether a connection must set it.</param>
/// <param name="Default">The value when unset.</param>
public sealed record ConnectionSetting(string Name, string Description, bool Required, string? Default);

/// <summary>Optional, for a provider whose connections declare differences that remove capabilities, such as the quirks of an
/// endpoint that speaks OpenAI's protocol (design 03, section 9). The catalogue applies it to every descriptor of the connection.</summary>
public interface IConnectionCapabilityLimiter
{
    /// <summary>The capabilities a model of the connection can have.</summary>
    /// <param name="settings">The connection's settings.</param>
    /// <param name="capabilities">The capabilities the sources describe.</param>
    /// <returns>The capabilities that remain.</returns>
    ModelCapabilities Limit(IReadOnlyDictionary<string, string> settings, ModelCapabilities capabilities);
}
