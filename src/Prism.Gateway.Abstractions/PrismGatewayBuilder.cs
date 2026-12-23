using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;

namespace Prism.Gateway;

/// <summary>Which stores the gateway uses (design 05, section 7; design 04, section 12).</summary>
public enum GatewayStoreMode
{
    /// <summary>The in-memory stores of the core, registered by <c>AddPrismGateway</c>.</summary>
    InMemory,

    /// <summary>Durable stores from an adapter package, such as <c>AddPostgreSqlStores</c>.</summary>
    External,

    /// <summary>No store: <see cref="PrismGatewayBuilder.WithoutStores"/>.</summary>
    None,
}

/// <summary>A connection that a provider package adds under its own name unless the configuration names one.</summary>
/// <param name="Name">The connection's name.</param>
/// <param name="Provider">The provider's identifier.</param>
/// <param name="Endpoint">An endpoint, or null for the provider's default.</param>
public sealed record DefaultConnectionRegistration(string Name, string Provider, Uri? Endpoint = null);

/// <summary>The composition entry point of Prism Gateway. One instance for each service collection (GW-PLT-12).</summary>
public sealed class PrismGatewayBuilder
{
    private readonly Dictionary<Type, Type> _hostRegistrations = [];

    /// <summary>Creates a builder over a service collection. <c>AddPrismGateway</c> makes the one instance.</summary>
    /// <param name="services">The services.</param>
    public PrismGatewayBuilder(IServiceCollection services) => Services = services ?? throw new ArgumentNullException(nameof(services));

    /// <summary>The service collection.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Which stores are in use.</summary>
    public GatewayStoreMode StoreMode { get; private set; } = GatewayStoreMode.InMemory;

    /// <summary>Whether the development authoriser that grants everything was asked for.</summary>
    public bool AuthorizeAllInDevelopment { get; private set; }

    /// <summary>Adds a third party's provider (GW-PRV-2).</summary>
    /// <typeparam name="T">The provider.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder AddModelProvider<T>()
        where T : class, IModelProvider
    {
        Services.TryAddSingleton<T>();
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelProvider, T>(sp => sp.GetRequiredService<T>()));
        return this;
    }

    /// <summary>Adds a provider instance.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder AddModelProvider(IModelProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Services.AddSingleton(provider);
        return this;
    }

    /// <summary>Adds a connection of the provider's name, used unless the configuration names one of that name.</summary>
    /// <param name="registration">The connection.</param>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder AddDefaultConnection(DefaultConnectionRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!Services.Any(d => d.ServiceType == typeof(DefaultConnectionRegistration) && Equals(d.ImplementationInstance, registration)))
        {
            Services.AddSingleton(registration);
        }

        return this;
    }

    /// <summary>Registers the host's secret provider.</summary>
    /// <typeparam name="T">The implementation.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseSecretProvider<T>()
        where T : class, ISecretProvider => UseHostInterface<ISecretProvider, T>();

    /// <summary>Registers the host's authoriser.</summary>
    /// <typeparam name="T">The implementation.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseAuthorizer<T>()
        where T : class, IGatewayAuthorizer => UseHostInterface<IGatewayAuthorizer, T>();

    /// <summary>Registers the host's endpoint guard.</summary>
    /// <typeparam name="T">The implementation.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseEndpointGuard<T>()
        where T : class, IEndpointGuard => UseHostInterface<IEndpointGuard, T>();

    /// <summary>Registers the host's redactor.</summary>
    /// <typeparam name="T">The implementation.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseRedactor<T>()
        where T : class, IRedactor => UseHostInterface<IRedactor, T>();

    /// <summary>Registers the host's audit sink.</summary>
    /// <typeparam name="T">The implementation.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseAuditSink<T>()
        where T : class, IGatewayAuditSink => UseHostInterface<IGatewayAuditSink, T>();

    /// <summary>Registers the host's source of connections, models, routes and defaults (GW-PRV-5).</summary>
    /// <typeparam name="T">The implementation.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseConnectionSource<T>()
        where T : class, IConnectionSource => UseHostInterface<IConnectionSource, T>();

    /// <summary>Adds a sink for usage records (GW-USE-8). Sinks accumulate.</summary>
    /// <typeparam name="T">The sink.</typeparam>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder AddUsageSink<T>()
        where T : class, IUsageSink
    {
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IUsageSink, T>());
        return this;
    }

    /// <summary>Adds a sink instance.</summary>
    /// <param name="sink">The sink.</param>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder AddUsageSink(IUsageSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Services.AddSingleton(sink);
        return this;
    }

    /// <summary>Runs the gateway with no store at all (GW-STO-5): no ledger, no quotas, sinks receive every record.</summary>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder WithoutStores()
    {
        if (StoreMode == GatewayStoreMode.External)
        {
            throw new GatewayConfigurationException("WithoutStores() was called after a store adapter was added. Remove one of the two calls.");
        }

        StoreMode = GatewayStoreMode.None;
        Services.RemoveAll<Storage.IUsageLedger>();
        Services.RemoveAll<Storage.IQuotaStore>();
        Services.RemoveAll<Storage.ITenantSettingsStore>();
        Services.RemoveAll<Storage.ITenantSettingsChanges>();
        Services.RemoveAll<Storage.IGatewayManagementReader>();
        Services.RemoveAll<Storage.ITenantDirectory>();
        Services.RemoveAll<Storage.IStoreHealthProbe>();
        return this;
    }

    /// <summary>Marks that a store adapter replaced the in-memory stores. Adapter packages call it.</summary>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder UseExternalStores()
    {
        if (StoreMode == GatewayStoreMode.None)
        {
            throw new GatewayConfigurationException("A store adapter was added after WithoutStores(). Remove one of the two calls.");
        }

        StoreMode = GatewayStoreMode.External;
        return this;
    }

    /// <summary>Grants every management permission. The host refuses to start outside the development environment.</summary>
    /// <returns>This builder.</returns>
    public PrismGatewayBuilder AuthorizeAllForDevelopment()
    {
        AuthorizeAllInDevelopment = true;
        return this;
    }

    private PrismGatewayBuilder UseHostInterface<TService, TImplementation>()
        where TService : class
        where TImplementation : class, TService
    {
        if (_hostRegistrations.TryGetValue(typeof(TService), out var existing))
        {
            if (existing != typeof(TImplementation))
            {
                throw new GatewayConfigurationException(
                    $"{typeof(TService).Name} is already registered as {existing.FullName}; a second registration as {typeof(TImplementation).FullName} is refused. " +
                    "Decide in the host's composition root which one to use, and register only that one.");
            }

            return this;
        }

        _hostRegistrations[typeof(TService)] = typeof(TImplementation);
        Services.RemoveAll<TService>();
        Services.AddSingleton<TService, TImplementation>();
        return this;
    }
}
