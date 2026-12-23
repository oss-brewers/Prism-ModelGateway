using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Tenancy;

namespace Prism.Gateway.Connections;

/// <summary>A connection resolved for a tenant: its definition, provider, endpoint and policy.</summary>
internal sealed record ResolvedConnection
{
    public required ConnectionDefinition Definition { get; init; }
    public required IModelProvider Provider { get; init; }
    public required Uri Endpoint { get; init; }
    public required IReadOnlyDictionary<string, string> Settings { get; init; }

    /// <summary>The tenant whose scope the credential reference resolves in; null for the deployment's.</summary>
    public string? CredentialTenant { get; init; }

    public bool CredentialOptional { get; init; }
    public required ModelRetryPolicy Retry { get; init; }
    public required EmbeddingBatchOptions EmbeddingBatch { get; init; }
    public ModelParameters? Parameters { get; init; }

    public string Name => Definition.Name;
}

/// <summary>Reads the operator's connections from configuration, and the connections that provider packages add by name.</summary>
internal sealed class DeploymentConnections(IOptionsMonitor<PrismGatewayOptions> options, IEnumerable<DefaultConnectionRegistration> defaults, IEnumerable<IModelProvider> providers)
{
    private readonly Dictionary<string, IModelProvider> _providers = providers.GroupBy(p => p.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    public IModelProvider? FindProvider(string id) => _providers.GetValueOrDefault(id);

    public IReadOnlyCollection<IModelProvider> Providers => _providers.Values;

    public ConnectionDefinition? Find(string name)
    {
        var current = options.CurrentValue;
        var registration = defaults.LastOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));
        if (current.Connections.TryGetValue(name, out var configured))
        {
            // Configuration wins; a connection that a builder method registered takes its provider from the registration when configuration names none.
            return FromOptions(name, configured, registration?.Provider);
        }

        return registration is null ? null : FromOptions(name, new ConnectionOptions { Provider = registration.Provider, Endpoint = registration.Endpoint?.ToString() });
    }

    public IReadOnlyList<string> Names =>
        options.CurrentValue.Connections.Keys.Concat(defaults.Select(d => d.Name)).Distinct(StringComparer.Ordinal).ToList();

    public ConnectionOptions? GetOptions(string name) => options.CurrentValue.Connections.GetValueOrDefault(name);

    private ConnectionDefinition FromOptions(string name, ConnectionOptions o, string? registeredProvider = null)
    {
        var providerId = o.Provider ?? registeredProvider ?? name;
        var provider = FindProvider(providerId);
        SecretReference? credential = o.Credential is not null ? new SecretReference(o.Credential)
            : provider?.Schema.CredentialRequired == false ? null : new SecretReference(name);
        return new ConnectionDefinition
        {
            Name = name,
            Provider = providerId,
            Endpoint = o.Endpoint is null ? null : new Uri(o.Endpoint, UriKind.Absolute),
            Settings = new Dictionary<string, string>(o.Settings, StringComparer.OrdinalIgnoreCase),
            Credential = credential,
            AllowInsecureTransport = o.AllowInsecureTransport,
            Parameters = ParameterConversion.ToParameters(o.Parameters),
            Retry = o.Retry?.ToPolicy(options.CurrentValue.Retry.ToPolicy(ModelRetryPolicy.Default)),
            Origin = ConnectionOrigin.Deployment,
            Version = VersionOf(JsonSerializer.Serialize(new { providerId, o.Endpoint, o.Credential, o.AllowInsecureTransport, o.Settings, o.Parameters, o.Retry })),
        };
    }

    internal static string VersionOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}

/// <summary>Converts parameters from configuration.</summary>
internal static class ParameterConversion
{
    public static ModelParameters? ToParameters(ParameterOptions? o)
    {
        if (o is null)
        {
            return null;
        }

        var additional = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in o.Additional)
        {
            try
            {
                additional[key] = JsonDocument.Parse(value).RootElement.Clone();
            }
            catch (JsonException)
            {
                additional[key] = JsonSerializer.SerializeToElement(value);
            }
        }

        return new ModelParameters
        {
            Temperature = o.Temperature,
            TopP = o.TopP,
            MaxOutputTokens = o.MaxOutputTokens,
            StopSequences = o.StopSequences,
            Seed = o.Seed,
            ReasoningEffort = o.ReasoningEffort,
            Additional = additional,
        };
    }
}

/// <summary>Caches a host source's answers for the settings expiry. A source that throws refuses the request (GW-SEC-9).</summary>
internal sealed class HostSourceCache(IOptionsMonitor<PrismGatewayOptions> options, TimeProvider time, IConnectionSource? source = null)
{
    private static readonly TimeSpan SourceTimeout = Diagnostics.TimeoutInventory.Check;
    private readonly ConcurrentDictionary<string, (object? Value, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public bool HasSource => source is not null;

    public ValueTask<ConnectionDefinition?> FindConnectionAsync(string tenant, string name, CancellationToken ct) =>
        GetAsync($"c\0{tenant}\0{name}", s => s.FindConnectionAsync(tenant, name, ct), ct);

    public ValueTask<IReadOnlyList<ModelDescriptor>?> ListModelsAsync(string tenant, string connection, CancellationToken ct) =>
        GetAsync<IReadOnlyList<ModelDescriptor>?>($"m\0{tenant}\0{connection}", async s => await s.ListModelsAsync(tenant, connection, ct), ct);

    public ValueTask<IReadOnlyList<ModelRef>?> FindRouteAsync(string tenant, string name, CancellationToken ct) =>
        GetAsync($"r\0{tenant}\0{name}", s => s.FindRouteAsync(tenant, name, ct), ct);

    public ValueTask<ModelRef?> FindDefaultAsync(string tenant, ModelKind kind, CancellationToken ct) =>
        GetAsync($"d\0{tenant}\0{kind}", s => s.FindDefaultAsync(tenant, kind, ct), ct);

    public ValueTask<IReadOnlyList<ConnectionDefinition>?> ListConnectionsAsync(string tenant, CancellationToken ct) =>
        GetAsync<IReadOnlyList<ConnectionDefinition>?>($"l\0{tenant}", async s => await s.ListConnectionsAsync(tenant, ct), ct);

    public void Invalidate(string tenant)
    {
        foreach (var key in _cache.Keys.Where(k => k.Split('\0')[1] == tenant))
        {
            _cache.TryRemove(key, out _);
        }
    }

    private async ValueTask<T?> GetAsync<T>(string key, Func<IConnectionSource, ValueTask<T>> read, CancellationToken ct)
    {
        if (source is null)
        {
            return default;
        }

        var now = time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && now - hit.At < options.CurrentValue.Tenancy.SettingsCacheExpiry)
        {
            return (T?)hit.Value;
        }

        T value;
        try
        {
            // A source that does not answer within 2 seconds refuses the request (design 06, section 11).
            value = await read(source).AsTask().WaitAsync(SourceTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new GatewayUnavailableException("The host's connection source could not be read. A retry can succeed.", ex);
        }

        _cache[key] = (value, now);
        return value;
    }
}

/// <summary>Looks a connection up in the order tenant, host, deployment (GW-PRV-4, design 03, section 2).</summary>
internal sealed class ConnectionResolver(DeploymentConnections deployment, HostSourceCache host, IOptionsMonitor<PrismGatewayOptions> options)
{
    public async ValueTask<ResolvedConnection> ResolveAsync(EffectiveTenantSettings tenant, string name, CancellationToken ct)
    {
        if (tenant.Settings.Connections.TryGetValue(name, out var own))
        {
            if (own.Provider is not null)
            {
                return Resolve(OwnConnection(tenant.Tenant, name, own), credentialTenant: tenant.Tenant);
            }

            // An overlay: the deployment's (or host's) connection of that name with the tenant's credential.
            var baseDefinition = await FindSharedAsync(tenant.Tenant, name, ct)
                ?? throw new ModelUnknownException(GatewayErrorCodes.ConnectionUnknown, $"The connection '{name}' is unknown.");
            var overlay = baseDefinition with
            {
                Credential = own.Credential ?? baseDefinition.Credential,
                Version = DeploymentConnections.VersionOf(baseDefinition.Version + "|tenant-credential|" + own.Credential?.Name),
            };
            return Resolve(overlay, credentialTenant: own.Credential is null ? null : tenant.Tenant);
        }

        var shared = await FindSharedAsync(tenant.Tenant, name, ct)
            ?? throw new ModelUnknownException(GatewayErrorCodes.ConnectionUnknown, $"The connection '{name}' is unknown.");
        return Resolve(shared, credentialTenant: shared.Origin == ConnectionOrigin.Host && shared.EndpointFromTenant ? tenant.Tenant : null);
    }

    private async ValueTask<ConnectionDefinition?> FindSharedAsync(string tenant, string name, CancellationToken ct)
    {
        var fromHost = await host.FindConnectionAsync(tenant, name, ct);
        if (fromHost is not null)
        {
            return fromHost with { Origin = ConnectionOrigin.Host };
        }

        return deployment.Find(name);
    }

    private static ConnectionDefinition OwnConnection(string tenant, string name, TenantConnection own) => new()
    {
        Name = name,
        Provider = own.Provider!,
        Endpoint = own.Endpoint,
        Settings = own.Settings,
        Credential = own.Credential,
        AllowInsecureTransport = own.AllowInsecureTransport,
        Origin = ConnectionOrigin.Tenant,
        EndpointFromTenant = own.Endpoint is not null,
        Version = DeploymentConnections.VersionOf(JsonSerializer.Serialize(new { tenant, own.Provider, own.Endpoint, own.Settings, credential = own.Credential?.Name, own.AllowInsecureTransport })),
    };

    private ResolvedConnection Resolve(ConnectionDefinition definition, string? credentialTenant)
    {
        var provider = deployment.FindProvider(definition.Provider)
            ?? throw new GatewayConfigurationException($"The connection '{definition.Name}' names the provider '{definition.Provider}', which is not registered. Register the provider's package.");
        var endpoint = definition.Endpoint ?? provider.Schema.DefaultEndpoint
            ?? throw new GatewayConfigurationException($"The connection '{definition.Name}' names no endpoint, and the provider '{provider.Id}' has none by default. Set the endpoint.");
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in provider.Schema.Settings.Where(s => s.Default is not null))
        {
            settings[setting.Name] = setting.Default!;
        }

        foreach (var (key, value) in definition.Settings)
        {
            settings[key] = value;
        }

        var current = options.CurrentValue;
        var deploymentPolicy = current.Retry.ToPolicy(ModelRetryPolicy.Default);
        var connectionOptions = definition.Origin == ConnectionOrigin.Deployment ? deployment.GetOptions(definition.Name) : null;
        return new ResolvedConnection
        {
            Definition = definition,
            Provider = provider,
            Endpoint = endpoint,
            Settings = settings,
            CredentialTenant = credentialTenant,
            CredentialOptional = !provider.Schema.CredentialRequired,
            Retry = definition.Retry ?? deploymentPolicy,
            EmbeddingBatch = connectionOptions?.EmbeddingBatch ?? new EmbeddingBatchOptions(),
            Parameters = definition.Parameters,
        };
    }
}

/// <summary>Checks a connection when the host starts or when a tenant's settings are written (design 03, section 2).</summary>
internal static class ConnectionValidator
{
    public static IEnumerable<string> Validate(string key, string providerId, Uri? endpoint, IReadOnlyDictionary<string, string> settings, SecretReference? credential,
        bool allowInsecure, IModelProvider? provider)
    {
        if (provider is null)
        {
            yield return $"`{key}:Provider` is '{providerId}', which is not a registered provider. Register its package, or name a registered provider.";
            yield break;
        }

        var effective = endpoint ?? provider.Schema.DefaultEndpoint;
        if (effective is null)
        {
            yield return $"`{key}:Endpoint` is not set and the provider '{providerId}' has no default. Set the endpoint.";
        }
        else if (effective.Scheme == Uri.UriSchemeHttp && !allowInsecure)
        {
            yield return $"`{key}:Endpoint` is `{effective}`, which is plain text. Use an https endpoint, or set `{key}:AllowInsecureTransport` to true.";
        }

        if (provider.Schema.CredentialRequired && credential is null)
        {
            yield return $"`{key}:Credential` is not set and the provider '{providerId}' requires one. Name a secret.";
        }

        var known = provider.Schema.Settings.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in settings.Keys.Where(k => !known.Contains(k)))
        {
            yield return $"`{key}:Settings:{name}` is not a setting of the provider '{providerId}'.";
        }
    }
}

/// <summary>Reasoning efforts by name.</summary>
internal static class ReasoningNames
{
    public static ReasoningEffort? Parse(string? name) =>
        name is not null && Enum.TryParse<ReasoningEffort>(name, ignoreCase: true, out var effort) ? effort : null;
}
