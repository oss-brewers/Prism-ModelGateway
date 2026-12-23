using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Diagnostics;

namespace Prism.Gateway.Configuration;

/// <summary>Validates the configuration when the host starts, and reports every error at once with the key and the fix (GW-EXT-5).</summary>
internal sealed class GatewayStartupCheck(
    IOptions<PrismGatewayOptions> options,
    PrismGatewayBuilder builder,
    ILogger<GatewayStartupCheck> logger,
    IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        PrismGatewayOptions value;
        try
        {
            value = options.Value;
        }
        catch (OptionsValidationException ex)
        {
            throw new GatewayConfigurationException(ex.Failures.ToList());
        }

        if (builder.AuthorizeAllInDevelopment)
        {
            var environment = services.GetService<IHostEnvironment>();
            if (environment is null || !environment.IsDevelopment())
            {
                throw new GatewayConfigurationException(
                    "AuthorizeAllForDevelopment() grants every management permission and is refused outside the Development environment. Register an authoriser with UseAuthorizer<T>().");
            }
        }

        foreach (var (name, connection) in value.Connections.Where(c => c.Value.AllowInsecureTransport))
        {
            Log.InsecureConnection(logger, name);
        }

        if (builder.StoreMode == GatewayStoreMode.None)
        {
            Log.NoStores(logger);
        }
        else if (builder.StoreMode == GatewayStoreMode.InMemory && value.Quotas.Defaults.ToQuotas().Any)
        {
            Log.InMemoryQuotas(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
