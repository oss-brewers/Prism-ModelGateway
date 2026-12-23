using Prism.Gateway.Providers.Anthropic;

namespace Prism.Gateway;

/// <summary>Registers the Anthropic provider.</summary>
public static class AnthropicGatewayBuilderExtensions
{
    /// <summary>Adds the Anthropic provider, and a connection named <c>anthropic</c> unless one is named.</summary>
    /// <param name="builder">The gateway's builder.</param>
    /// <param name="connection">The connection's name.</param>
    /// <returns>The builder.</returns>
    public static PrismGatewayBuilder AddAnthropic(this PrismGatewayBuilder builder, string connection = AnthropicModelProvider.ProviderId)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddModelProvider<AnthropicModelProvider>().AddDefaultConnection(new DefaultConnectionRegistration(connection, AnthropicModelProvider.ProviderId));
    }
}
