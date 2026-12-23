using Prism.Gateway.Providers.Ollama;

namespace Prism.Gateway;

/// <summary>Registers the Ollama provider.</summary>
public static class OllamaGatewayBuilderExtensions
{
    /// <summary>Adds the Ollama provider, and a connection named <c>ollama</c> unless one is named. The default endpoint is plain text, so the
    /// connection must set <c>AllowInsecureTransport</c> in configuration.</summary>
    /// <param name="builder">The gateway's builder.</param>
    /// <param name="connection">The connection's name.</param>
    /// <returns>The builder.</returns>
    public static PrismGatewayBuilder AddOllama(this PrismGatewayBuilder builder, string connection = OllamaModelProvider.ProviderId)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddModelProvider<OllamaModelProvider>().AddDefaultConnection(new DefaultConnectionRegistration(connection, OllamaModelProvider.ProviderId));
    }
}
