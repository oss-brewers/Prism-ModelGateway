using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Connections;
using Prism.Gateway.Providers;
using Prism.Gateway.Resolution;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Tokens;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Catalogue;

/// <summary>A descriptor whose fields may be absent, for merging sources field by field.</summary>
internal sealed record DescriptorPatch(ModelKind? Kind, ModelCapabilities? Capabilities, int? ContextWindow, int? MaxOutputTokens,
    int? EmbeddingDimensions, string? TokenizerId, IReadOnlyList<int>? ShortenedDimensions)
{
    public static DescriptorPatch From(ModelDescriptor d) =>
        new(d.Kind, d.Capabilities, d.ContextWindow, d.MaxOutputTokens, d.EmbeddingDimensions, d.TokenizerId, d.ShortenedDimensions.Count > 0 ? d.ShortenedDimensions : null);

    public static DescriptorPatch From(CatalogueEntryOptions o)
    {
        ModelCapabilities? capabilities = null;
        if (o.Capabilities is not null)
        {
            var value = ModelCapabilities.None;
            foreach (var name in o.Capabilities)
            {
                if (Enum.TryParse<ModelCapabilities>(name, ignoreCase: true, out var c))
                {
                    value |= c;
                }
            }

            capabilities = value;
        }

        return new(o.Kind, capabilities, o.ContextWindow, o.MaxOutputTokens, o.EmbeddingDimensions, o.TokenizerId, o.ShortenedDimensions);
    }

    /// <summary>This patch over a lower one: each field of this one wins where it is present.</summary>
    public DescriptorPatch Over(DescriptorPatch lower) => new(
        Kind ?? lower.Kind,
        Capabilities ?? lower.Capabilities,
        ContextWindow ?? lower.ContextWindow,
        MaxOutputTokens ?? lower.MaxOutputTokens,
        EmbeddingDimensions ?? lower.EmbeddingDimensions,
        TokenizerId ?? lower.TokenizerId,
        ShortenedDimensions ?? lower.ShortenedDimensions);

    public ModelDescriptor? ToDescriptor(ModelRef reference) => Kind is null ? null
        : new ModelDescriptor(reference, Kind.Value, Capabilities ?? ModelCapabilities.None, ContextWindow, MaxOutputTokens, EmbeddingDimensions, TokenizerId)
        {
            ShortenedDimensions = ShortenedDimensions ?? [],
        };
}

/// <summary>Merges the four sources of a descriptor, a higher one winning field by field (GW-CAT-2).</summary>
internal static partial class DescriptorMerger
{
    [GeneratedRegex(@"-(\d{8}|\d{4}-\d{2}-\d{2})$")]
    private static partial Regex DateSuffix();

    public static ModelDescriptor? FindInTable(IReadOnlyList<ModelDescriptor> table, string model)
    {
        var exact = table.FirstOrDefault(d => string.Equals(d.Reference.Model, model, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var undated = DateSuffix().Replace(model, string.Empty);
        return undated == model ? null : table.FirstOrDefault(d => string.Equals(d.Reference.Model, undated, StringComparison.Ordinal));
    }

    public static ModelDescriptor? Merge(ModelRef reference, CatalogueEntryOptions? operatorEntry, ModelDescriptor? host, ModelDescriptor? provider, ModelDescriptor? shipped)
    {
        DescriptorPatch? merged = null;
        foreach (var patch in new[] { shipped is null ? null : DescriptorPatch.From(shipped), provider is null ? null : DescriptorPatch.From(provider),
                     host is null ? null : DescriptorPatch.From(host), operatorEntry is null ? null : DescriptorPatch.From(operatorEntry) })
        {
            if (patch is not null)
            {
                merged = merged is null ? patch : patch.Over(merged);
            }
        }

        return merged?.ToDescriptor(reference);
    }
}

/// <summary>The catalogue (design 03, section 5): what a model is and can do, for a tenant.</summary>
internal sealed class ModelCatalogue(
    TenantSettingsProvider settings,
    ConnectionResolver connections,
    HostSourceCache host,
    ConnectionContextFactory contexts,
    IOptionsMonitor<PrismGatewayOptions> options,
    TokenCounterRegistry tokenCounters,
    PriceTable prices,
    TimeProvider time) : IModelCatalogue
{
    private static readonly TimeSpan ProviderDescriptionLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (ModelDescriptor? Descriptor, DateTimeOffset At)> _providerDescriptions = new(StringComparer.Ordinal);

    internal RouteResolver? Routes { get; set; }

    public async ValueTask<ModelDescriptor> DescribeAsync(string tenant, ModelRef model, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        var effective = await settings.GetAsync(tenant, ct);
        if (!effective.IsModelPermitted(model))
        {
            throw Unknown(model);
        }

        ResolvedConnection connection;
        try
        {
            connection = await connections.ResolveAsync(effective, model.Connection, ct);
        }
        catch (ModelUnknownException)
        {
            throw Unknown(model);
        }

        return await DescribeAsync(tenant, connection, model, ct) ?? throw Unknown(model);
    }

    public async ValueTask<ModelDescriptor?> DescribeAsync(string tenant, ResolvedConnection connection, ModelRef model, CancellationToken ct)
    {
        options.CurrentValue.Catalogue.TryGetValue(model.ToString(), out var operatorEntry);
        var hostModels = await host.ListModelsAsync(tenant, model.Connection, ct);
        var hostDescriptor = hostModels?.FirstOrDefault(d => string.Equals(d.Reference.Model, model.Model, StringComparison.Ordinal));
        var shipped = DescriptorMerger.FindInTable(connection.Provider.DescribeKnownModels(connection.Name), model.Model);
        ModelDescriptor? described = null;
        if (operatorEntry?.Kind is null && hostDescriptor is null && shipped is null)
        {
            described = await ProviderDescriptionAsync(tenant, connection, model, ct);
        }

        var merged = DescriptorMerger.Merge(model, operatorEntry, hostDescriptor, described, shipped is null ? null : shipped with { Reference = model });
        if (merged is not null && connection.Provider is IConnectionCapabilityLimiter limiter)
        {
            merged = merged with { Capabilities = limiter.Limit(connection.Settings, merged.Capabilities) };
        }

        return merged;
    }

    public async ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        var effective = await settings.GetAsync(tenant, ct);
        if (!effective.IsConnectionPermitted(connection))
        {
            throw new ModelUnknownException(GatewayErrorCodes.ConnectionUnknown, $"The connection '{connection}' is unknown.");
        }

        var resolved = await connections.ResolveAsync(effective, connection, ct);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in options.CurrentValue.Catalogue.Keys)
        {
            if (ModelRef.TryParse(key, out var r) && r.Connection == connection)
            {
                names.Add(r.Model);
            }
        }

        foreach (var d in await host.ListModelsAsync(tenant, connection, ct) ?? [])
        {
            names.Add(d.Reference.Model);
        }

        foreach (var d in resolved.Provider.DescribeKnownModels(connection))
        {
            names.Add(d.Reference.Model);
        }

        try
        {
            var context = await contexts.CreateAsync(tenant, resolved, ct);
            foreach (var name in await resolved.Provider.ListModelsAsync(context, ct))
            {
                names.Add(name);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A provider that cannot list leaves the models the other sources describe.
        }

        var result = new List<ModelDescriptor>();
        foreach (var name in names)
        {
            var reference = new ModelRef(connection, name);
            if (!effective.IsModelPermitted(reference))
            {
                continue;
            }

            var descriptor = await DescribeAsync(tenant, resolved, reference, ct);
            if (descriptor is not null)
            {
                result.Add(descriptor);
            }
        }

        return result;
    }

    public async ValueTask<ResolvedRoute> ResolveAsync(string tenant, ModelTarget target, IReadOnlyList<ModelRef> fallbacks, CancellationToken ct)
    {
        var resolver = Routes ?? throw new InvalidOperationException("The route resolver is not wired.");
        GatewayTenants.Validate(tenant);
        var effective = await settings.GetAsync(tenant, ct);
        var models = await resolver.ResolveAsync(effective, target, fallbacks, kind: null, ModelCapabilities.None, ct);
        return new ResolvedRoute(models.Select(m => m.Descriptor).ToList());
    }

    public ITokenCounter GetTokenCounter(ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return tokenCounters.Get(model.TokenizerId);
    }

    public decimal? EstimateCost(ModelDescriptor model, long inputTokens, long outputTokens)
    {
        ArgumentNullException.ThrowIfNull(model);
        return CostCalculator.Compute(prices.Current.Find(model.Reference), inputTokens, 0, 0, outputTokens);
    }

    private async ValueTask<ModelDescriptor?> ProviderDescriptionAsync(string tenant, ResolvedConnection connection, ModelRef model, CancellationToken ct)
    {
        var key = $"{tenant}\0{connection.Definition.Version}\0{model}";
        var now = time.GetUtcNow();
        if (_providerDescriptions.TryGetValue(key, out var hit) && now - hit.At < ProviderDescriptionLifetime)
        {
            return hit.Descriptor;
        }

        ModelDescriptor? descriptor;
        try
        {
            var context = await contexts.CreateAsync(tenant, connection, ct);
            descriptor = await connection.Provider.DescribeAsync(context, model.Model, ct);
        }
        catch (Exception ex) when (ex is ModelException and not (ModelUnavailableException or ModelTimeoutException))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            descriptor = null;
        }

        descriptor = descriptor is null ? null : descriptor with { Reference = model };
        _providerDescriptions[key] = (descriptor, now);
        return descriptor;
    }

    private static ModelUnknownException Unknown(ModelRef model) =>
        new(GatewayErrorCodes.ModelUnknown, $"The model '{model}' is unknown. No source describes it, or it is not available to the tenant.", model);
}
