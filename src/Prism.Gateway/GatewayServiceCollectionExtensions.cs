using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway;
using Prism.Gateway.Audit;
using Prism.Gateway.Catalogue;
using Prism.Gateway.Configuration;
using Prism.Gateway.Connections;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.Lifecycle;
using Prism.Gateway.Management;
using Prism.Gateway.Net;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Quotas;
using Prism.Gateway.RateLimiting;
using Prism.Gateway.Resolution;
using Prism.Gateway.Security;
using Prism.Gateway.Storage;
using Prism.Gateway.Storage.InMemory;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Tokens;
using Prism.Gateway.Usage;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>The composition entry point of Prism Gateway (design 01, section 5).</summary>
public static class GatewayServiceCollectionExtensions
{
    /// <summary>Registers the engine with the in-memory stores, the configuration secret provider and an authoriser that grants nothing.
    /// That is a working gateway with no external service but a model provider (GW-DX-1). Services are added with <c>TryAdd</c>, so a host's
    /// registration wins. A second call adds nothing and returns the same builder (GW-PLT-12).</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">The configuration that holds <c>Prism:Gateway</c>; null to use the host's.</param>
    /// <param name="configure">Changes to the options, applied after configuration.</param>
    /// <returns>The one builder of this service collection.</returns>
    public static PrismGatewayBuilder AddPrismGateway(this IServiceCollection services, IConfiguration? configuration = null, Action<PrismGatewayOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.Where(d => d.ServiceType == typeof(PrismGatewayBuilder)).Select(d => d.ImplementationInstance).OfType<PrismGatewayBuilder>().FirstOrDefault();
        if (existing is not null)
        {
            return existing;
        }

        var builder = new PrismGatewayBuilder(services);
        services.AddSingleton(builder);

        // Configuration and its validation, at start-up (GW-EXT-5, GW-PLT-6).
        services.AddOptions();
        services.AddSingleton<IConfigureOptions<PrismGatewayOptions>>(sp => new GatewayOptionsSetup(configuration ?? sp.GetService<IConfiguration>()));
        services.AddSingleton<IOptionsChangeTokenSource<PrismGatewayOptions>>(sp =>
            new ConfigurationChangeTokenSource<PrismGatewayOptions>(Options.Options.DefaultName, configuration ?? sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build()));
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.AddSingleton<IValidateOptions<PrismGatewayOptions>, GatewayOptionsValidator>();
        services.AddHostedService<GatewayStartupCheck>();

        // The platform.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRetryRandom, SharedRetryRandom>();
        services.TryAddSingleton<IGatewayTransportFactory, SocketsTransportFactory>();
        services.TryAddSingleton<GatewayTelemetry>();

        // Host interfaces with their defaults (design 06).
        services.TryAddSingleton<ISecretProvider>(sp => new ConfigurationSecretProvider(configuration ?? sp.GetService<IConfiguration>()));
        services.TryAddSingleton<IEndpointGuard, DenyTenantEndpointsGuard>();
        services.TryAddSingleton<IGatewayAuthorizer>(sp => builder.AuthorizeAllInDevelopment ? new DevelopmentAuthorizer() : new DenyAllAuthorizer());
        services.TryAddSingleton<IGatewayAuditSink, LoggingAuditSink>();

        // The in-memory stores (design 05, section 7). An adapter package replaces them; WithoutStores() removes them.
        services.TryAddSingleton<InMemoryGatewayData>();
        services.TryAddSingleton<InMemoryUsageLedger>();
        services.TryAddSingleton<InMemoryQuotaStore>();
        services.TryAddSingleton<InMemoryTenantSettingsStore>();
        services.TryAddSingleton<IUsageLedger>(sp => sp.GetRequiredService<InMemoryUsageLedger>());
        services.TryAddSingleton<ITenantDirectory>(sp => sp.GetRequiredService<InMemoryUsageLedger>());
        services.TryAddSingleton<IQuotaStore>(sp => sp.GetRequiredService<InMemoryQuotaStore>());
        services.TryAddSingleton<ITenantSettingsStore>(sp => sp.GetRequiredService<InMemoryTenantSettingsStore>());
        services.TryAddSingleton<ITenantSettingsChanges>(sp => sp.GetRequiredService<InMemoryTenantSettingsStore>());
        services.TryAddSingleton<IGatewayManagementReader, InMemoryGatewayManagementReader>();

        // The engine.
        services.TryAddSingleton<TenantSettingsProvider>();
        services.TryAddSingleton<DeploymentConnections>();
        services.TryAddSingleton<HostSourceCache>();
        services.TryAddSingleton<ConnectionResolver>();
        services.TryAddSingleton<GatewayTransport>();
        services.TryAddSingleton<GatewayAuditWriter>();
        services.TryAddSingleton<ConnectionContextFactory>();
        services.TryAddSingleton<TokenCounterRegistry>();
        services.TryAddSingleton<PriceTable>();
        services.TryAddSingleton<ModelCatalogue>();
        services.TryAddSingleton<IModelCatalogue>(sp =>
        {
            _ = sp.GetRequiredService<RouteResolver>(); // wires the catalogue's resolver
            return sp.GetRequiredService<ModelCatalogue>();
        });
        services.TryAddSingleton(sp =>
        {
            var catalogue = sp.GetRequiredService<ModelCatalogue>();
            var resolver = ActivatorUtilities.CreateInstance<RouteResolver>(sp, catalogue);
            catalogue.Routes = resolver;
            return resolver;
        });
        services.TryAddSingleton<RateLimiterRegistry>();
        services.TryAddSingleton<PipelineFactory>();
        services.TryAddSingleton<ModelClientCache>();
        services.TryAddSingleton<UsageSinkDispatcher>();
        services.TryAddSingleton<ChannelUsageRecorder>();
        services.TryAddSingleton<IUsageRecorder>(sp => sp.GetRequiredService<ChannelUsageRecorder>());
        services.AddHostedService<UsageFlushService>();
        services.TryAddSingleton<TenantLimitsSource>();
        services.TryAddSingleton<QuotaWarnings>();
        services.TryAddSingleton<QuotaCounterCache>();
        services.TryAddSingleton<QuotaGate>();
        services.TryAddSingleton<GatewayServices>();
        services.TryAddSingleton<ModelGateway>();
        services.TryAddSingleton<IModelGateway>(sp =>
        {
            _ = sp.GetRequiredService<RouteResolver>(); // wires the catalogue's resolver
            return sp.GetRequiredService<ModelGateway>();
        });

        // Management (design 06, sections 4 and 5).
        services.TryAddSingleton<AuthorizationGate>();
        services.TryAddSingleton<UsageReader>();
        services.TryAddSingleton<IUsageReader>(sp => sp.GetRequiredService<UsageReader>());
        services.TryAddSingleton<TenantSettingsValidator>();
        services.TryAddSingleton<ConnectionChecker>();
        services.TryAddSingleton<GatewayAdministration>();
        services.TryAddSingleton<IGatewayAdministration>(sp =>
        {
            _ = sp.GetRequiredService<RouteResolver>();
            return sp.GetRequiredService<GatewayAdministration>();
        });
        services.TryAddSingleton(sp => new UsageRetention(
            sp.GetService<IUsageLedger>() ?? throw UsageReader.NoStore(),
            sp.GetRequiredService<IOptionsMonitor<PrismGatewayOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<TenantSettingsProvider>(),
            sp.GetService<ITenantDirectory>()));
        return builder;
    }
}
