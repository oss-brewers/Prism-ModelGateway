using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Tenancy;

namespace Prism.Gateway.Resolution;

/// <summary>The one service that resolves a model, a route or a default to a client (GW-API-1, design 03, section 3).</summary>
internal sealed class ModelGateway(
    TenantSettingsProvider settings,
    RouteResolver routes,
    GatewayServices services,
    IOptionsMonitor<PrismGatewayOptions> options) : IModelGateway
{
    public async ValueTask<IChatClient> GetChatClientAsync(ModelRequest request, CancellationToken ct)
    {
        var (scope, models) = await PrepareAsync(request, ModelKind.Chat, ct);
        var metering = models.Select(m => new UsageMeteringChatClient(m, scope)).ToList();
        IChatClient inner = metering.Count == 1 ? metering[0] : new FallbackChatClient(metering, scope);
        return new QuotaChatClient(inner, scope);
    }

    public async ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRequest request, CancellationToken ct)
    {
        var (scope, models) = await PrepareAsync(request, ModelKind.Embedding, ct);
        return new QuotaEmbeddingGenerator(new UsageMeteringEmbeddingGenerator(models[0], scope), scope);
    }

    public async ValueTask<IReranker> GetRerankerAsync(ModelRequest request, CancellationToken ct)
    {
        var (scope, models) = await PrepareAsync(request, ModelKind.Rerank, ct);
        return new QuotaReranker(new UsageMeteringReranker(models[0], scope), scope);
    }

    private async ValueTask<(RequestScope Scope, IReadOnlyList<ResolvedModel> Models)> PrepareAsync(ModelRequest request, ModelKind kind, CancellationToken ct)
    {
        Validate(request);
        var effective = await settings.GetAsync(request.Tenant, ct);
        var models = await routes.ResolveAsync(effective, request.Target, request.Fallbacks, kind, request.Requires, ct);

        // Step 5 for the first model: building fetches the credential and checks a tenant's endpoint, so that trouble refuses the request
        // here. Fallback models are prepared when they are needed.
        var first = models[0];
        switch (kind)
        {
            case ModelKind.Chat:
                (await services.Cache.AcquireChatAsync(request.Tenant, effective, first, ct)).Dispose();
                break;
            case ModelKind.Embedding:
                (await services.Cache.AcquireEmbeddingAsync(request.Tenant, effective, first, ct)).Dispose();
                break;
            default:
                (await services.Cache.AcquireRerankerAsync(request.Tenant, effective, first, ct)).Dispose();
                break;
        }

        return (new RequestScope(request, effective, models, services, kind), models);
    }

    private void Validate(ModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        GatewayTenants.Validate(request.Tenant, nameof(request));
        if (options.CurrentValue.Tenancy.Mode == TenancyMode.SingleTenant && !string.Equals(request.Tenant, GatewayTenants.Default, StringComparison.Ordinal))
        {
            throw new ArgumentException($"This host is single-tenant: a request names the tenant '{GatewayTenants.Default}', or uses ModelRequest.For.", nameof(request));
        }

        ArgumentNullException.ThrowIfNull(request.Target, nameof(request));
        if (request.Use is null || string.IsNullOrWhiteSpace(request.Use.Feature))
        {
            throw new ArgumentException("A request states the feature that the call serves (GW-API-2).", nameof(request));
        }

        if (request.Use.Tags.Validate() is { } tagError)
        {
            throw new ArgumentException($"The request's tags are invalid: {tagError}. Tags are identifiers, never content.", nameof(request));
        }
    }
}
