using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Prism.Gateway;
using Prism.Gateway.Providers;
using Prism.Gateway.Testing;

/// <summary>Lets the sample run with no key: a scripted model stands in for the vendor's under the connection <c>anthropic</c>.</summary>
internal static class Offline
{
    public static PrismGatewayBuilder UseScriptedModelWhenNoKey(this PrismGatewayBuilder builder, IConfiguration configuration)
    {
        if (!string.IsNullOrEmpty(configuration["Prism:Gateway:Secrets:anthropic"]))
        {
            return builder;
        }

        var scripted = new ScriptedModelProvider("anthropic");
        scripted.AddChatModel("claude-sonnet-5-5", new ScriptedChatClient(new ScriptedResponse { Text = "Hello there, friend!", Repeat = true }));
        builder.Services.RemoveAll<IModelProvider>();
        builder.AddModelProvider(scripted);
        return builder;
    }
}
