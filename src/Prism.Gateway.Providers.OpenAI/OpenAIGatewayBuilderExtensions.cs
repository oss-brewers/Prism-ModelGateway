using Prism.Gateway.Providers.OpenAI;

namespace Prism.Gateway;

/// <summary>Registers the OpenAI provider.</summary>
public static class OpenAIGatewayBuilderExtensions
{
    /// <summary>Adds the OpenAI provider, and a connection named <c>openai</c> unless one is named.</summary>
    /// <param name="builder">The gateway's builder.</param>
    /// <param name="connection">The connection's name.</param>
    /// <returns>The builder.</returns>
    public static PrismGatewayBuilder AddOpenAI(this PrismGatewayBuilder builder, string connection = OpenAIModelProvider.ProviderId)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddModelProvider<OpenAIModelProvider>().AddDefaultConnection(new DefaultConnectionRegistration(connection, OpenAIModelProvider.ProviderId));
    }

    /// <summary>Adds the provider of endpoints that speak OpenAI's protocol. The connection must name its endpoint in configuration.</summary>
    /// <param name="builder">The gateway's builder.</param>
    /// <param name="connection">The connection's name.</param>
    /// <returns>The builder.</returns>
    public static PrismGatewayBuilder AddOpenAICompatible(this PrismGatewayBuilder builder, string connection)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddModelProvider<OpenAICompatibleModelProvider>();
    }
}
