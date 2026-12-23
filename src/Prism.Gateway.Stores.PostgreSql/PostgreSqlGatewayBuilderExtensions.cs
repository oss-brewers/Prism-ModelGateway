using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Storage;
using Prism.Gateway.Stores.PostgreSql;

namespace Prism.Gateway;

/// <summary>Registers the PostgreSQL stores: the default backend of every shipped host of the Prism AI suite.</summary>
public static class PostgreSqlGatewayBuilderExtensions
{
    /// <summary>Replaces the in-memory stores with the PostgreSQL ledger, quota store, settings store, change notification, management reader, the
    /// start-up schema check and the daily roll-up (design 05, section 3).</summary>
    /// <param name="builder">The gateway's builder.</param>
    /// <param name="configuration">The configuration that holds <c>Prism:Gateway:Stores:PostgreSql</c>; null to use the host's.</param>
    /// <param name="configure">Changes to the options.</param>
    /// <returns>The builder.</returns>
    public static PrismGatewayBuilder AddPostgreSqlStores(this PrismGatewayBuilder builder, IConfiguration? configuration = null, Action<PostgreSqlStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        builder.UseExternalStores();
        var options = services.AddOptions<PostgreSqlStoreOptions>();
        if (configuration is not null)
        {
            options.Bind(configuration.GetSection(PostgreSqlStoreOptions.SectionName));
        }
        else
        {
            options.Configure<IServiceProvider>((o, sp) => sp.GetService<IConfiguration>()?.GetSection(PostgreSqlStoreOptions.SectionName).Bind(o));
        }

        if (configure is not null)
        {
            options.Configure(configure);
        }

        options.ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PostgreSqlStoreOptions>, PostgreSqlStoreOptionsValidator>(sp => new PostgreSqlStoreOptionsValidator(sp.GetService<NpgsqlDataSource>())));
        services.TryAddSingleton(sp => sp.GetService<NpgsqlDataSource>() is { } host
            ? new GatewayDataSource(host, sp.GetRequiredService<IOptions<PostgreSqlStoreOptions>>())
            : new GatewayDataSource(NpgsqlDataSource.Create(sp.GetRequiredService<IOptions<PostgreSqlStoreOptions>>().Value.ConnectionString!), sp.GetRequiredService<IOptions<PostgreSqlStoreOptions>>()));
        services.TryAddSingleton<PostgreSqlUsageLedger>();
        services.Replace(ServiceDescriptor.Singleton<IUsageLedger>(sp => sp.GetRequiredService<PostgreSqlUsageLedger>()));
        services.Replace(ServiceDescriptor.Singleton<ITenantDirectory>(sp => sp.GetRequiredService<PostgreSqlUsageLedger>()));
        services.Replace(ServiceDescriptor.Singleton<IQuotaStore, PostgreSqlQuotaStore>());
        services.Replace(ServiceDescriptor.Singleton<ITenantSettingsStore, PostgreSqlTenantSettingsStore>());
        services.Replace(ServiceDescriptor.Singleton<ITenantSettingsChanges, PostgreSqlTenantSettingsChanges>());
        services.Replace(ServiceDescriptor.Singleton<IGatewayManagementReader, PostgreSqlGatewayManagementReader>());
        services.Replace(ServiceDescriptor.Singleton<IStoreHealthProbe, PostgreSqlStoreHealthProbe>());
        services.AddHostedService<SchemaGuard>();
        services.TryAddSingleton<UsageRollupService>();
        services.AddHostedService(sp => sp.GetRequiredService<UsageRollupService>());
        services.TryAddSingleton(TimeProvider.System);
        return builder;
    }
}
