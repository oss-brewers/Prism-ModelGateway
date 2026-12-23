using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Testing;

/// <summary>A gateway with a scripted provider, in-memory stores, a fake clock and an authoriser that grants what the test says, in one call.</summary>
public sealed class GatewayTestHost : IAsyncDisposable
{
    private readonly List<IHostedService> _hosted;
    private bool _stopped;

    private GatewayTestHost(ServiceProvider services, FakeTimeProvider time, ScriptedModelProvider provider, RecordingUsageSink sink, string tenant, List<IHostedService> hosted)
    {
        Services = services;
        Time = time;
        Provider = provider;
        Sink = sink;
        Tenant = tenant;
        _hosted = hosted;
    }

    /// <summary>The services of the host.</summary>
    public ServiceProvider Services { get; }

    /// <summary>The fake clock; advance it to drive timeouts, backoff and expiry without waiting.</summary>
    public FakeTimeProvider Time { get; }

    /// <summary>The scripted provider, under the connection <c>scripted</c>.</summary>
    public ScriptedModelProvider Provider { get; }

    /// <summary>A sink that receives every usage record.</summary>
    public RecordingUsageSink Sink { get; }

    /// <summary>The tenant that <see cref="Request(string, string?)"/> uses.</summary>
    public string Tenant { get; }

    /// <summary>The gateway.</summary>
    public IModelGateway Gateway => Services.GetRequiredService<IModelGateway>();

    /// <summary>The catalogue.</summary>
    public IModelCatalogue Catalogue => Services.GetRequiredService<IModelCatalogue>();

    /// <summary>Management operations.</summary>
    public IGatewayAdministration Administration => Services.GetRequiredService<IGatewayAdministration>();

    /// <summary>Usage reads.</summary>
    public IUsageReader Usage => Services.GetRequiredService<IUsageReader>();

    /// <summary>The ledger.</summary>
    public IUsageLedger Ledger => Services.GetRequiredService<IUsageLedger>();

    /// <summary>A caller for management operations; the test authoriser grants it what <see cref="Builder.Grant"/> gave.</summary>
    public static ClaimsPrincipal Operator { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "operator")], "test"));

    /// <summary>Starts a builder.</summary>
    /// <returns>A builder.</returns>
    public static Builder Create() => new();

    /// <summary>A request for a model of the scripted connection, for the host's tenant.</summary>
    /// <param name="model">A model name, or a full reference.</param>
    /// <param name="feature">The feature.</param>
    /// <returns>The request.</returns>
    public ModelRequest Request(string model, string? feature = null) => new()
    {
        Tenant = Tenant,
        Target = model.Contains('/', StringComparison.Ordinal) ? ModelRef.Parse(model) : new ModelRef("scripted", model),
        Use = new ModelUse(feature ?? "test"),
    };

    /// <summary>A chat client for a model of the host's tenant.</summary>
    /// <param name="model">The model.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The client.</returns>
    public ValueTask<IChatClient> ChatAsync(string model, CancellationToken ct = default) => Gateway.GetChatClientAsync(Request(model), ct);

    /// <summary>Appends every waiting usage record to the ledger.</summary>
    /// <returns>A task.</returns>
    public Task FlushAsync() => Services.GetRequiredService<IUsageRecorder>().FlushAsync(CancellationToken.None);

    /// <summary>Stops the hosted services, as an ordered shutdown does.</summary>
    /// <returns>A task.</returns>
    public async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        var stop = Task.Run(StopServicesAsync);

        // The shutdown waits on the fake clock (retries of a failing ledger, the shutdown timeout): drive it so that a test never hangs.
        for (var i = 0; i < 3000 && !stop.IsCompleted; i++)
        {
            await Task.Delay(1);
            if (!stop.IsCompleted)
            {
                Time.Advance(TimeSpan.FromMilliseconds(500));
            }
        }

        await stop;
    }

    private async Task StopServicesAsync()
    {
        foreach (var service in _hosted.AsEnumerable().Reverse())
        {
            if (service is IHostedLifecycleService lifecycle)
            {
                await lifecycle.StoppingAsync(CancellationToken.None);
            }

            await service.StopAsync(CancellationToken.None);
        }

        foreach (var service in _hosted.AsEnumerable().Reverse().OfType<IHostedLifecycleService>())
        {
            await service.StoppedAsync(CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await Services.DisposeAsync();
    }

    /// <summary>Builds a <see cref="GatewayTestHost"/>.</summary>
    public sealed class Builder
    {
        private readonly Dictionary<string, string?> _configuration = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Action<IServiceCollection>> _services = [];
        private readonly List<Action<PrismGatewayBuilder>> _gateway = [];
        private readonly List<Action<ScriptedModelProvider>> _models = [];
        private readonly HashSet<string> _grants = new(StringComparer.Ordinal);
        private readonly List<(string Tenant, TenantQuotas Quotas)> _quotas = [];
        private readonly List<(string Tenant, TenantModelSettings Settings)> _settings = [];
        private string _tenant = "tenant-a";
        private DateTimeOffset _start = new(2027, 1, 15, 10, 0, 0, TimeSpan.Zero);
        private bool _startHosted = true;

        internal Builder()
        {
        }

        /// <summary>The tenant of <see cref="Request(string, string?)"/>.</summary>
        /// <param name="tenant">The tenant.</param>
        /// <returns>This builder.</returns>
        public Builder WithTenant(string tenant)
        {
            _tenant = tenant;
            return this;
        }

        /// <summary>Declares a chat model with a script.</summary>
        /// <param name="model">The model's name.</param>
        /// <param name="script">Its answers.</param>
        /// <returns>This builder.</returns>
        public Builder WithModel(string model, params ScriptedResponse[] script)
        {
            _models.Add(p => p.AddChatModel(model).Enqueue(script));
            return this;
        }

        /// <summary>Declares a model on the scripted provider.</summary>
        /// <param name="declare">Declares it.</param>
        /// <returns>This builder.</returns>
        public Builder WithModels(Action<ScriptedModelProvider> declare)
        {
            _models.Add(declare);
            return this;
        }

        /// <summary>Adds a price, in USD per million tokens.</summary>
        /// <param name="model">The model, <c>connection/model</c>.</param>
        /// <param name="inputPerMillion">The input price.</param>
        /// <param name="outputPerMillion">The output price.</param>
        /// <returns>This builder.</returns>
        public Builder WithPrices(string model, decimal inputPerMillion, decimal outputPerMillion)
        {
            _configuration[$"Prism:Gateway:Prices:{model}:InputPerMillion"] = inputPerMillion.ToString(CultureInfo.InvariantCulture);
            _configuration[$"Prism:Gateway:Prices:{model}:OutputPerMillion"] = outputPerMillion.ToString(CultureInfo.InvariantCulture);
            return this;
        }

        /// <summary>Assigns quotas to a tenant.</summary>
        /// <param name="tenant">The tenant.</param>
        /// <param name="quotas">The limits.</param>
        /// <returns>This builder.</returns>
        public Builder WithQuota(string tenant, TenantQuotas quotas)
        {
            _quotas.Add((tenant, quotas));
            return this;
        }

        /// <summary>Writes a tenant's settings before the test.</summary>
        /// <param name="tenant">The tenant.</param>
        /// <param name="settings">The settings.</param>
        /// <returns>This builder.</returns>
        public Builder WithTenantSettings(string tenant, TenantModelSettings settings)
        {
            _settings.Add((tenant, settings));
            return this;
        }

        /// <summary>Sets a configuration key, relative to <c>Prism:Gateway:</c> unless it starts with <c>Prism:</c>.</summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value.</param>
        /// <returns>This builder.</returns>
        public Builder WithSetting(string key, string? value)
        {
            ArgumentNullException.ThrowIfNull(key);
            _configuration[key.StartsWith("Prism:", StringComparison.Ordinal) ? key : "Prism:Gateway:" + key] = value;
            return this;
        }

        /// <summary>Changes the services.</summary>
        /// <param name="configure">The change.</param>
        /// <returns>This builder.</returns>
        public Builder WithServices(Action<IServiceCollection> configure)
        {
            _services.Add(configure);
            return this;
        }

        /// <summary>Changes the gateway's composition.</summary>
        /// <param name="configure">The change.</param>
        /// <returns>This builder.</returns>
        public Builder WithGateway(Action<PrismGatewayBuilder> configure)
        {
            _gateway.Add(configure);
            return this;
        }

        /// <summary>Grants management permissions to every caller.</summary>
        /// <param name="permissions">The permissions; none grants every one.</param>
        /// <returns>This builder.</returns>
        public Builder Grant(params string[] permissions)
        {
            foreach (var permission in permissions.Length == 0 ? GatewayPermissions.All : permissions)
            {
                _grants.Add(permission);
            }

            return this;
        }

        /// <summary>Runs the gateway from a cassette: the model replays what was recorded.</summary>
        /// <param name="model">The model's name.</param>
        /// <param name="cassette">The cassette.</param>
        /// <returns>This builder.</returns>
        public Builder WithCassette(string model, Cassette cassette)
        {
            ArgumentNullException.ThrowIfNull(cassette);
            _models.Add(p => p.SetChatClient(model, new ReplayChatClient(cassette)));
            if (cassette.Embeddings.Count > 0)
            {
                _models.Add(p => p.AddEmbeddingModel(model + "-embeddings", cassette.Embeddings.First().Value.Length, new RecordedEmbeddingGenerator(cassette)));
            }

            return this;
        }

        /// <summary>The instant the fake clock starts at.</summary>
        /// <param name="start">The instant.</param>
        /// <returns>This builder.</returns>
        public Builder StartingAt(DateTimeOffset start)
        {
            _start = start;
            return this;
        }

        /// <summary>Leaves the hosted services stopped, so that the test starts them.</summary>
        /// <returns>This builder.</returns>
        public Builder WithoutStarting()
        {
            _startHosted = false;
            return this;
        }

        /// <summary>Builds and starts the host.</summary>
        /// <returns>The host.</returns>
        public async Task<GatewayTestHost> BuildAsync()
        {
            var time = new FakeTimeProvider(_start);
            var provider = new ScriptedModelProvider { Time = time };
            foreach (var declare in _models)
            {
                declare(provider);
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(_configuration).Build();
            var sink = new RecordingUsageSink();
            var services = new ServiceCollection();
            services.AddLogging(l => l.SetMinimumLevel(LogLevel.Debug));
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<IGatewayAuthorizer>(new GrantingAuthorizer(_grants));
            var gateway = services.AddPrismGateway(configuration)
                .AddModelProvider(provider)
                .AddDefaultConnection(new DefaultConnectionRegistration("scripted", provider.Id))
                .AddUsageSink(sink);
            foreach (var configure in _gateway)
            {
                configure(gateway);
            }

            foreach (var configure in _services)
            {
                configure(services);
            }

            var built = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false });
            var hosted = built.GetServices<IHostedService>().ToList();
            var host = new GatewayTestHost(built, time, provider, sink, _tenant, hosted);
            if (_startHosted)
            {
                foreach (var service in hosted)
                {
                    if (service is IHostedLifecycleService lifecycle)
                    {
                        await lifecycle.StartingAsync(CancellationToken.None);
                    }

                    await service.StartAsync(CancellationToken.None);
                }

                foreach (var service in hosted.OfType<IHostedLifecycleService>())
                {
                    await service.StartedAsync(CancellationToken.None);
                }
            }

            var quotaStore = built.GetService<IQuotaStore>();
            foreach (var (tenant, quotas) in _quotas)
            {
                if (quotaStore is not null)
                {
                    await quotaStore.SetLimitsAsync(tenant, quotas, "test", CancellationToken.None);
                }
            }

            var settingsStore = built.GetService<ITenantSettingsStore>();
            foreach (var (tenant, settings) in _settings)
            {
                if (settingsStore is not null)
                {
                    var current = await settingsStore.GetAsync(tenant, null, CancellationToken.None);
                    await settingsStore.UpdateAsync(tenant, settings, current?.Version ?? 0, "test", CancellationToken.None);
                }
            }

            return host;
        }
    }

    /// <summary>Grants the permissions the test named, to every caller.</summary>
    private sealed class GrantingAuthorizer(HashSet<string> grants) : IGatewayAuthorizer
    {
        public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
            ValueTask.FromResult(grants.Contains(permission));
    }
}
