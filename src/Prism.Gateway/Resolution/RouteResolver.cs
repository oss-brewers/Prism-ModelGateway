using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Prism.Gateway.Catalogue;
using Prism.Gateway.Configuration;
using Prism.Gateway.Connections;
using Prism.Gateway.Tenancy;

namespace Prism.Gateway.Resolution;

/// <summary>A model of a resolved route, with the connection it is reached through.</summary>
internal sealed record ResolvedModel(ModelDescriptor Descriptor, ResolvedConnection Connection)
{
    public ModelRef Reference => Descriptor.Reference;
}

/// <summary>Resolves a target to a route, each model to a connection and a descriptor, and checks the tenant's policy:
/// steps 2 to 4 of design 03, section 3.</summary>
internal sealed class RouteResolver(
    HostSourceCache host,
    ConnectionResolver connections,
    ModelCatalogue catalogue,
    IOptionsMonitor<PrismGatewayOptions> options,
    TimeProvider time)
{
    private readonly ConcurrentDictionary<RouteKey, (IReadOnlyList<ResolvedModel> Models, DateTimeOffset At)> _cache = new();

    public async ValueTask<IReadOnlyList<ResolvedModel>> ResolveAsync(EffectiveTenantSettings tenant, ModelTarget target, IReadOnlyList<ModelRef> fallbacks,
        ModelKind? kind, ModelCapabilities requires, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (kind is ModelKind.Embedding or ModelKind.Rerank && fallbacks.Count > 0)
        {
            throw new ArgumentException($"A request for a {kind} model cannot have fallbacks: the outputs of two models cannot be compared (GW-RES-4).", nameof(fallbacks));
        }

        var key = new RouteKey(tenant.Tenant, tenant.Version, target, string.Join("|", fallbacks), kind, requires);
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && now - hit.At < options.CurrentValue.Tenancy.SettingsCacheExpiry)
        {
            return hit.Models;
        }

        var references = await TargetToReferencesAsync(tenant, target, kind, ct);
        foreach (var fallback in fallbacks)
        {
            if (!references.Contains(fallback))
            {
                references.Add(fallback);
            }
        }

        if (kind is ModelKind.Embedding or ModelKind.Rerank && references.Count > 1)
        {
            throw new GatewayConfigurationException($"The route '{target}' has {references.Count} models; a route for {kind} models has exactly one (GW-RES-4).");
        }

        var models = new List<ResolvedModel>(references.Count);
        foreach (var reference in references)
        {
            models.Add(await ResolveModelAsync(tenant, reference, kind, requires, ct));
        }

        if (models.Select(m => m.Descriptor.Kind).Distinct().Count() > 1)
        {
            throw new GatewayConfigurationException($"The route '{target}' mixes kinds of model. Every model of a route has the same kind.");
        }

        _cache[key] = (models, now);
        return models;
    }

    public void Invalidate(string tenant)
    {
        foreach (var key in _cache.Keys.Where(k => k.Tenant == tenant))
        {
            _cache.TryRemove(key, out _);
        }
    }

    private async ValueTask<ResolvedModel> ResolveModelAsync(EffectiveTenantSettings tenant, ModelRef reference, ModelKind? kind, ModelCapabilities requires, CancellationToken ct)
    {
        if (!tenant.IsModelPermitted(reference))
        {
            throw new ModelNotPermittedException($"The tenant may not use the model '{reference}'.", reference);
        }

        var connection = await connections.ResolveAsync(tenant, reference.Connection, ct);
        var descriptor = await catalogue.DescribeAsync(tenant.Tenant, connection, reference, ct)
            ?? throw new ModelUnknownException(GatewayErrorCodes.ModelUnknown, $"The model '{reference}' is unknown: no source describes it.", reference);
        if (kind is not null && descriptor.Kind != kind)
        {
            throw new ModelCapabilityException(reference, ModelCapabilities.None, $"The model '{reference}' is a {descriptor.Kind} model, not a {kind} model.");
        }

        CallRequirements.Check(descriptor, requires);
        return new ResolvedModel(descriptor, connection);
    }

    private async ValueTask<List<ModelRef>> TargetToReferencesAsync(EffectiveTenantSettings tenant, ModelTarget target, ModelKind? kind, CancellationToken ct)
    {
        switch (target)
        {
            case ModelTarget.Model model:
                return [model.Reference];
            case ModelTarget.Route route:
                return await RouteAsync(tenant, route.Name, ct)
                    ?? throw new ModelUnknownException(GatewayErrorCodes.RouteUnknown, $"The route '{route.Name}' is unknown.");
            case ModelTarget.Default @default:
                var wanted = kind ?? @default.Kind;
                if (tenant.Settings.Defaults.TryGetValue(@default.Kind, out var tenantDefault))
                {
                    return [tenantDefault];
                }

                if (await host.FindDefaultAsync(tenant.Tenant, @default.Kind, ct) is { } hostDefault)
                {
                    return [hostDefault];
                }

                if (options.CurrentValue.Defaults.TryGetValue(@default.Kind.ToString(), out var configured))
                {
                    if (ModelRef.TryParse(configured, out var reference))
                    {
                        return [reference];
                    }

                    return await RouteAsync(tenant, configured, ct)
                        ?? throw new ModelUnknownException(GatewayErrorCodes.RouteUnknown, $"The default of the kind {@default.Kind} names the route '{configured}', which is unknown.");
                }

                throw new ModelUnknownException(GatewayErrorCodes.ModelUnknown, $"No default model is set for the kind {wanted}. Set Prism:Gateway:Defaults:{wanted}, or name a model.");
            default:
                throw new ArgumentException($"Unknown target {target}.", nameof(target));
        }
    }

    private async ValueTask<List<ModelRef>?> RouteAsync(EffectiveTenantSettings tenant, string name, CancellationToken ct)
    {
        if (tenant.Settings.Routes.TryGetValue(name, out var tenantRoute))
        {
            if (tenantRoute.Count == 0)
            {
                throw new ModelNotPermittedException($"No model of the route '{name}' is still permitted to the tenant.");
            }

            return [.. tenantRoute];
        }

        if (await host.FindRouteAsync(tenant.Tenant, name, ct) is { } hostRoute)
        {
            return [.. hostRoute];
        }

        if (options.CurrentValue.Routes.TryGetValue(name, out var configured))
        {
            return configured.Select(ModelRef.Parse).ToList();
        }

        return null;
    }

    private sealed record RouteKey(string Tenant, int Version, ModelTarget Target, string Fallbacks, ModelKind? Kind, ModelCapabilities Requires);
}
