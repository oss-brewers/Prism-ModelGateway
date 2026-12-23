using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Providers;

namespace Prism.Gateway.Configuration;

/// <summary>Binds <c>Prism:Gateway</c>, flattening nested connection settings such as <c>Settings:Quirks:NoTools</c>.</summary>
internal sealed class GatewayOptionsSetup(IConfiguration? configuration) : IConfigureOptions<PrismGatewayOptions>
{
    public void Configure(PrismGatewayOptions options)
    {
        if (configuration is null)
        {
            return;
        }

        var section = configuration.GetSection(PrismGatewayOptions.SectionName);
        section.Bind(options);
        foreach (var connection in section.GetSection("Connections").GetChildren())
        {
            if (!options.Connections.TryGetValue(connection.Key, out var target))
            {
                continue;
            }

            target.Settings.Clear();
            foreach (var (key, value) in connection.GetSection("Settings").AsEnumerable(makePathsRelative: true))
            {
                if (value is not null)
                {
                    target.Settings[key] = value;
                }
            }
        }
    }
}

/// <summary>Validates every section, and reports every error at once with the key, the value found and the fix (GW-EXT-5).</summary>
internal sealed class GatewayOptionsValidator(IEnumerable<IModelProvider> providers, IEnumerable<DefaultConnectionRegistration> defaultConnections, PrismGatewayBuilder builder,
    ILogger<GatewayOptionsValidator>? logger = null)
    : IValidateOptions<PrismGatewayOptions>
{
    private const string Root = PrismGatewayOptions.SectionName;
    private int _validated;

    public ValidateOptionsResult Validate(string? name, PrismGatewayOptions options)
    {
        var errors = Collect(options);
        if (errors.Count == 0)
        {
            Interlocked.Exchange(ref _validated, 1);
            return ValidateOptionsResult.Success;
        }

        // At start-up the error is thrown, so that the first reader of the options, wherever it is, reports every error with the key and the fix.
        // A reload at run time never fails a call: the error is logged, and the parts read at run time keep what is in effect (design 01, section 6).
        if (Volatile.Read(ref _validated) == 0)
        {
            throw new GatewayConfigurationException(errors);
        }

        logger?.LogError("A reloaded Prism Gateway configuration is invalid; the price table in effect stays. {Errors}", string.Join(" ", errors));
        return ValidateOptionsResult.Success;
    }

    public List<string> Collect(PrismGatewayOptions options)
    {
        var errors = new List<string>();
        var providerMap = providers.GroupBy(p => p.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        ValidateTenancy(options.Tenancy, errors);
        ValidateRetry($"{Root}:Retry", options.Retry, ModelRetryPolicy.Default, errors);
        var connectionNames = new HashSet<string>(defaultConnections.Select(d => d.Name), StringComparer.Ordinal);
        foreach (var (connectionName, connection) in options.Connections)
        {
            connectionNames.Add(connectionName);
            var registered = defaultConnections.LastOrDefault(d => string.Equals(d.Name, connectionName, StringComparison.Ordinal))?.Provider;
            ValidateConnection(connectionName, connection, registered, options, providerMap, errors);
        }

        ValidateCatalogue(options, connectionNames, errors);
        ValidateRoutes(options, connectionNames, errors);
        ValidateDefaults(options, connectionNames, errors);
        ValidatePrices(options, errors);
        ValidateRateLimits(options, connectionNames, errors);
        ValidateQuotas(options, errors);
        ValidateUsage(options.Usage, errors);
        Positive($"{Root}:Secrets:MaxAge", options.Secrets.MaxAge, errors);
        Positive($"{Root}:Secrets:ReadTimeout", options.Secrets.ReadTimeout, errors);
        Positive($"{Root}:Redaction:Timeout", options.Redaction.Timeout, errors);
        if (options.Stores.InMemory.MaxRecordsPerTenant < 1)
        {
            errors.Add($"`{Root}:Stores:InMemory:MaxRecordsPerTenant` is {options.Stores.InMemory.MaxRecordsPerTenant}. Use a value of at least 1.");
        }

        if (string.IsNullOrWhiteSpace(options.Currency) || options.Currency.Length != 3)
        {
            errors.Add($"`{Root}:Currency` is '{options.Currency}'. Use a three-letter ISO 4217 code, such as USD.");
        }

        return errors;
    }

    private static void ValidateTenancy(TenancyOptions tenancy, List<string> errors)
    {
        Positive($"{Root}:Tenancy:SettingsCacheExpiry", tenancy.SettingsCacheExpiry, errors);
        Positive($"{Root}:Tenancy:ClientIdleExpiry", tenancy.ClientIdleExpiry, errors);
        if (tenancy.MaxCachedClients < 1)
        {
            errors.Add($"`{Root}:Tenancy:MaxCachedClients` is {tenancy.MaxCachedClients}. Use a value of at least 1.");
        }
    }

    internal static void ValidateRetry(string key, RetryOptions retry, ModelRetryPolicy basePolicy, List<string> errors)
    {
        var policy = retry.ToPolicy(basePolicy);
        if (policy.MaxAttempts is < 1 or > 10)
        {
            errors.Add($"`{key}:MaxAttempts` is {policy.MaxAttempts}. Use a value from 1 to 10; 1 switches retry off.");
        }

        Positive($"{key}:BaseDelay", policy.BaseDelay, errors);
        if (policy.MaxDelay < policy.BaseDelay)
        {
            errors.Add($"`{key}:MaxDelay` is {policy.MaxDelay}, less than BaseDelay {policy.BaseDelay}. Use a value not less than BaseDelay.");
        }

        Positive($"{key}:AttemptTimeout", policy.AttemptTimeout, errors);
        if (policy.TotalTimeout < policy.AttemptTimeout)
        {
            errors.Add($"`{key}:TotalTimeout` is {policy.TotalTimeout}, less than AttemptTimeout {policy.AttemptTimeout}. Use a value not less than AttemptTimeout.");
        }
    }

    private static void ValidateConnection(string name, ConnectionOptions connection, string? registeredProvider, PrismGatewayOptions options, Dictionary<string, IModelProvider> providerMap, List<string> errors)
    {
        var key = $"{Root}:Connections:{name}";
        if (!IsConnectionName(name))
        {
            errors.Add($"`{key}` has an invalid name. Use lower-case letters, digits and hyphens.");
        }

        var providerId = connection.Provider ?? registeredProvider ?? name; // configuration may complete a connection that a builder method registered
        if (!providerMap.TryGetValue(providerId, out var provider))
        {
            errors.Add($"`{key}:Provider` is '{providerId}', which is not a registered provider. Register it (for example with AddAnthropic(), AddOpenAI() or AddOllama()), or set the provider to one of: {string.Join(", ", providerMap.Keys.Order(StringComparer.Ordinal))}.");
        }

        Uri? endpoint = null;
        if (connection.Endpoint is not null && !Uri.TryCreate(connection.Endpoint, UriKind.Absolute, out endpoint))
        {
            errors.Add($"`{key}:Endpoint` is '{connection.Endpoint}', which is not an absolute address. Use an absolute https address.");
        }

        endpoint ??= provider?.Schema.DefaultEndpoint;
        if (endpoint is null && provider is not null)
        {
            errors.Add($"`{key}:Endpoint` is not set, and the provider '{providerId}' has no default endpoint. Set the endpoint of the connection.");
        }

        if (endpoint is not null && endpoint.Scheme == Uri.UriSchemeHttp && !connection.AllowInsecureTransport)
        {
            errors.Add($"`{key}:Endpoint` is `{endpoint}`, which is plain text. Use an https endpoint, or set `{key}:AllowInsecureTransport` to true.");
        }
        else if (endpoint is not null && endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add($"`{key}:Endpoint` uses the scheme '{endpoint.Scheme}'. Use https.");
        }

        if (provider is not null)
        {
            foreach (var setting in provider.Schema.Settings.Where(s => s.Required && s.Default is null && !connection.Settings.ContainsKey(s.Name)))
            {
                errors.Add($"`{key}:Settings:{setting.Name}` is not set and the provider '{providerId}' requires it: {setting.Description}");
            }

            var known = provider.Schema.Settings.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var setting in connection.Settings.Keys.Where(k => !known.Contains(k) && !string.Equals(k, "Proxy", StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"`{key}:Settings:{setting}` is not a setting of the provider '{providerId}'. Use one of: {string.Join(", ", known.Order(StringComparer.Ordinal))}.");
            }
        }

        if (connection.Retry is not null)
        {
            ValidateRetry($"{key}:Retry", connection.Retry, options.Retry.ToPolicy(ModelRetryPolicy.Default), errors);
        }

        ValidateParameters($"{key}:Parameters", connection.Parameters, errors);
        var batch = connection.EmbeddingBatch;
        if (batch.MaxInputs < 1 || batch.MaxTokens < 1 || batch.Concurrency < 1)
        {
            errors.Add($"`{key}:EmbeddingBatch` has MaxInputs {batch.MaxInputs}, MaxTokens {batch.MaxTokens} and Concurrency {batch.Concurrency}. Use values of at least 1.");
        }
    }

    private static void ValidateParameters(string key, ParameterOptions? parameters, List<string> errors)
    {
        if (parameters?.ReasoningEffort is { } effort && !Enum.TryParse<ReasoningEffort>(effort, ignoreCase: true, out _))
        {
            errors.Add($"`{key}:ReasoningEffort` is '{effort}'. Use one of: {string.Join(", ", Enum.GetNames<ReasoningEffort>())}.");
        }

        if (parameters?.Temperature is < 0)
        {
            errors.Add($"`{key}:Temperature` is {parameters.Temperature}. Use a value that is not negative.");
        }
    }

    private static void ValidateCatalogue(PrismGatewayOptions options, HashSet<string> connections, List<string> errors)
    {
        foreach (var (reference, entry) in options.Catalogue)
        {
            var key = $"{Root}:Catalogue:{reference}";
            if (!ModelRef.TryParse(reference, out _))
            {
                errors.Add($"`{key}` is not a model reference. Write the key as 'connection/model'.");
            }

            foreach (var capability in entry.Capabilities ?? [])
            {
                if (!Enum.TryParse<ModelCapabilities>(capability, ignoreCase: true, out _))
                {
                    errors.Add($"`{key}:Capabilities` has '{capability}'. Use names of: {string.Join(", ", Enum.GetNames<ModelCapabilities>().Where(n => n != "None"))}.");
                }
            }

            if (entry.ContextWindow is < 1 || entry.MaxOutputTokens is < 1 || entry.EmbeddingDimensions is < 1)
            {
                errors.Add($"`{key}` has a size below 1. Use positive values for ContextWindow, MaxOutputTokens and EmbeddingDimensions.");
            }

            ValidateParameters($"{key}:Parameters", entry.Parameters, errors);
        }
    }

    private static void ValidateRoutes(PrismGatewayOptions options, HashSet<string> connections, List<string> errors)
    {
        foreach (var (route, members) in options.Routes)
        {
            var key = $"{Root}:Routes:{route}";
            if (members.Count == 0)
            {
                errors.Add($"`{key}` is empty. List one to {RouteRules.MaxModels} model references.");
            }

            if (members.Count > RouteRules.MaxModels)
            {
                errors.Add($"`{key}` has {members.Count} models. A route has at most {RouteRules.MaxModels}.");
            }

            foreach (var member in members)
            {
                if (!ModelRef.TryParse(member, out var reference))
                {
                    errors.Add($"`{key}` has '{member}', which is not a model reference. A route names models as 'connection/model', not routes.");
                }
                else if (!connections.Contains(reference.Connection))
                {
                    errors.Add($"`{key}` names the connection '{reference.Connection}', which does not exist. Add `{Root}:Connections:{reference.Connection}` or correct the route.");
                }
            }
        }
    }

    private static void ValidateDefaults(PrismGatewayOptions options, HashSet<string> connections, List<string> errors)
    {
        foreach (var (kind, value) in options.Defaults)
        {
            var key = $"{Root}:Defaults:{kind}";
            if (!Enum.TryParse<ModelKind>(kind, ignoreCase: true, out _))
            {
                errors.Add($"`{key}` is not a kind. Use Chat, Embedding or Rerank.");
            }

            if (ModelRef.TryParse(value, out var reference))
            {
                if (!connections.Contains(reference.Connection))
                {
                    errors.Add($"`{key}` is '{value}', whose connection does not exist. Add the connection or correct the default.");
                }
            }
            else if (!options.Routes.ContainsKey(value))
            {
                errors.Add($"`{key}` is '{value}', which is neither a model reference nor a route. Use 'connection/model' or the name of a route.");
            }
        }
    }

    private static void ValidatePrices(PrismGatewayOptions options, List<string> errors)
    {
        foreach (var (reference, price) in options.Prices)
        {
            foreach (var error in PriceRules.Validate(reference, price))
            {
                errors.Add(error);
            }
        }
    }

    private static void ValidateRateLimits(PrismGatewayOptions options, HashSet<string> connections, List<string> errors)
    {
        Positive($"{Root}:RateLimits:InteractiveMaxWait", options.RateLimits.InteractiveMaxWait, errors, allowZero: true);
        if (options.RateLimits.OutputEstimate < 0)
        {
            errors.Add($"`{Root}:RateLimits:OutputEstimate` is {options.RateLimits.OutputEstimate}. Use a value that is not negative.");
        }

        foreach (var (connection, limit) in options.RateLimits.Connections)
        {
            var key = $"{Root}:RateLimits:Connections:{connection}";
            if (!connections.Contains(connection))
            {
                errors.Add($"`{key}` names a connection that does not exist. Add the connection or remove the limit.");
            }

            if (limit.RequestsPerMinute is < 1 || limit.TokensPerMinute is < 1)
            {
                errors.Add($"`{key}` has a limit below 1. Use a positive value, or leave the limit out.");
            }
        }
    }

    private void ValidateQuotas(PrismGatewayOptions options, List<string> errors)
    {
        var quotas = options.Quotas;
        Positive($"{Root}:Quotas:MaxStaleness", quotas.MaxStaleness, errors);
        Positive($"{Root}:Quotas:ReadTimeout", quotas.ReadTimeout, errors);
        if (quotas.WarningShare is <= 0 or > 1)
        {
            errors.Add($"`{Root}:Quotas:WarningShare` is {quotas.WarningShare.ToString(CultureInfo.InvariantCulture)}. Use a share greater than 0 and at most 1.");
        }

        var defaults = quotas.Defaults;
        if (defaults.TokensPerDay is < 0 || defaults.TokensPerMonth is < 0 || defaults.CostPerDay is < 0 || defaults.CostPerMonth is < 0)
        {
            errors.Add($"`{Root}:Quotas:Defaults` has a negative limit. Use 0 or more.");
        }

        if (builder.StoreMode == GatewayStoreMode.None && (defaults.ToQuotas().Any || quotas.Enabled == true))
        {
            errors.Add($"`{Root}:Quotas` sets a quota, but the gateway runs with no store (WithoutStores()). Register a store, or remove the quota.");
        }
    }

    private static void ValidateUsage(UsageOptions usage, List<string> errors)
    {
        var key = $"{Root}:Usage";
        if (usage.Capacity < 1 || usage.BatchSize < 1 || usage.FlushConcurrency < 1 || usage.AppendRetries < 1 || usage.SinkQueueCapacity < 1 || usage.SinkRetries < 0)
        {
            errors.Add($"`{key}` has Capacity {usage.Capacity}, BatchSize {usage.BatchSize}, FlushConcurrency {usage.FlushConcurrency}, AppendRetries {usage.AppendRetries}, SinkQueueCapacity {usage.SinkQueueCapacity}. Use values of at least 1.");
        }

        Positive($"{key}:FlushInterval", usage.FlushInterval, errors);
        Positive($"{key}:MaxWait", usage.MaxWait, errors, allowZero: true);
        Positive($"{key}:ShutdownTimeout", usage.ShutdownTimeout, errors);
        Positive($"{key}:SinkTimeout", usage.SinkTimeout, errors);
        if (usage.RetentionMonths < 1 || usage.DailyRetentionMonths < 1)
        {
            errors.Add($"`{key}:RetentionMonths` and `{key}:DailyRetentionMonths` must be at least 1.");
        }

        if (usage.MinRetentionDays < 1 || usage.MinRetentionDays > usage.RetentionMonths * 31)
        {
            errors.Add($"`{key}:MinRetentionDays` is {usage.MinRetentionDays}. Use a value from 1 to the deployment's retention of {usage.RetentionMonths} months.");
        }
    }

    private static void Positive(string key, TimeSpan value, List<string> errors, bool allowZero = false)
    {
        if (value < TimeSpan.Zero || (!allowZero && value == TimeSpan.Zero))
        {
            errors.Add($"`{key}` is {value}. Use a duration greater than {(allowZero ? "or equal to " : "")}zero, such as 00:00:05.");
        }
    }

    internal static bool IsConnectionName(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}

/// <summary>The rules for a route (design 03, section 7).</summary>
internal static class RouteRules
{
    public const int MaxModels = 5;
}

/// <summary>The rules for a price entry (design 04, section 4).</summary>
internal static class PriceRules
{
    public static IEnumerable<string> Validate(string reference, ModelPriceOptions price)
    {
        var key = $"{PrismGatewayOptions.SectionName}:Prices:{reference}";
        if (!ModelRef.TryParse(reference, out _))
        {
            yield return $"`{key}` is not a model reference. Write the key as 'connection/model'.";
        }

        if (price.InputPerMillion is null)
        {
            yield return $"`{key}:InputPerMillion` is not set. Every price entry needs an input price; a free model has prices of 0.";
        }

        foreach (var (field, value) in new (string, decimal?)[]
                 {
                     ("InputPerMillion", price.InputPerMillion), ("OutputPerMillion", price.OutputPerMillion),
                     ("CachedInputPerMillion", price.CachedInputPerMillion), ("CacheWritePerMillion", price.CacheWritePerMillion),
                     ("PerThousandUnits", price.PerThousandUnits),
                 })
        {
            if (value is < 0)
            {
                yield return $"`{key}:{field}` is {value}. Use a price that is not negative.";
            }
        }
    }
}
