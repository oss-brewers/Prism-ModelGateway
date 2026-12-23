using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Prism.Gateway.Configuration;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Storage;
using Prism.Gateway.Storage.InMemory;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Conformance.Tests;

internal static class InMemory
{
    public static ValueTask<StoreSet> Stores()
    {
        var data = new InMemoryGatewayData();
        var settings = new InMemoryTenantSettingsStore(data, new FakeTimeProvider());
        return ValueTask.FromResult(new StoreSet(new InMemoryUsageLedger(data, Options.Create(new PrismGatewayOptions())), new InMemoryQuotaStore(data), settings, settings));
    }
}

/// <summary>TCK-GATEWAY-STORE on the in-memory stores.</summary>
[Trait("Category", "Conformance")]
public sealed class InMemoryStoreConformance : StoreConformance
{
    protected override ValueTask<StoreSet> CreateStoresAsync() => InMemory.Stores();
}

/// <summary>TCK-GATEWAY-TENANCY on the in-memory stores.</summary>
[Trait("Category", "Conformance")]
public sealed class InMemoryTenancyConformance : TenancyConformance
{
    protected override ValueTask<StoreSet> CreateStoresAsync() => InMemory.Stores();
}

/// <summary>TCK-MODEL-CHAT on the scripted provider.</summary>
[Trait("Category", "Conformance")]
public sealed class ScriptedChatConformance : ChatModelConformance
{
    private ScriptedChatClient? _client;

    protected override IChatModelProvider CreateProvider()
    {
        var provider = new ScriptedModelProvider();
        _client = provider.AddChatModel(ModelName);
        return provider;
    }

    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new ScriptedConformanceBackend(_client!);
}

/// <summary>TCK-MODEL-EMBED on the scripted provider.</summary>
[Trait("Category", "Conformance")]
public sealed class ScriptedEmbeddingConformance : EmbeddingModelConformance
{
    protected override IEmbeddingModelProvider CreateProvider()
    {
        var provider = new ScriptedModelProvider();
        provider.AddEmbeddingModel(ModelName, Dimensions);
        return provider;
    }

    protected override (HttpMessageHandler Transport, Func<int> Requests) CreateTransport() => (new HttpClientHandler(), () => 0);
}

/// <summary>TCK-MODEL-RERANK on the scripted provider: the only run of it in version 1.0.</summary>
[Trait("Category", "Conformance")]
public sealed class ScriptedRerankConformance : RerankModelConformance
{
    protected override IReranker CreateReranker() => new ScriptedReranker();
}

/// <summary>The connection-source suite on an in-memory source.</summary>
[Trait("Category", "Conformance")]
public sealed class InMemoryConnectionSourceConformance : ConnectionSourceConformance
{
    protected override ValueTask<(IConnectionSource Source, Func<ValueTask> ChangeConnectionA)> CreateSourceAsync(string tenantA, string tenantB)
    {
        var source = new DictionarySource();
        source.Connections[(tenantA, "conn-a")] = new ConnectionDefinition { Name = "conn-a", Provider = "scripted", Version = "1" };
        source.Connections[(tenantB, "conn-b")] = new ConnectionDefinition { Name = "conn-b", Provider = "scripted", Version = "1" };
        source.Models[(tenantA, "conn-a")] = [new ModelDescriptor(new ModelRef("conn-a", "m"), ModelKind.Chat, ModelCapabilities.Streaming)];
        source.Routes[(tenantA, "route-a")] = [new ModelRef("conn-a", "m")];
        source.Defaults[(tenantA, ModelKind.Chat)] = new ModelRef("conn-a", "m");
        return ValueTask.FromResult<(IConnectionSource, Func<ValueTask>)>((source, () =>
        {
            source.Connections[(tenantA, "conn-a")] = source.Connections[(tenantA, "conn-a")] with { Version = "2" };
            return ValueTask.CompletedTask;
        }));
    }

    private sealed class DictionarySource : IConnectionSource
    {
        public Dictionary<(string, string), ConnectionDefinition> Connections { get; } = [];
        public Dictionary<(string, string), List<ModelDescriptor>> Models { get; } = [];
        public Dictionary<(string, string), List<ModelRef>> Routes { get; } = [];
        public Dictionary<(string, ModelKind), ModelRef> Defaults { get; } = [];
        public ValueTask<ConnectionDefinition?> FindConnectionAsync(string tenant, string name, CancellationToken ct) => ValueTask.FromResult(Connections.GetValueOrDefault((tenant, name)));
        public ValueTask<IReadOnlyList<ConnectionDefinition>> ListConnectionsAsync(string tenant, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<ConnectionDefinition>>(Connections.Where(c => c.Key.Item1 == tenant).Select(c => c.Value).ToList());
        public ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<ModelDescriptor>>(Models.GetValueOrDefault((tenant, connection)) ?? []);
        public ValueTask<IReadOnlyList<ModelRef>?> FindRouteAsync(string tenant, string name, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<ModelRef>?>(Routes.GetValueOrDefault((tenant, name)));
        public ValueTask<ModelRef?> FindDefaultAsync(string tenant, ModelKind kind, CancellationToken ct) => ValueTask.FromResult<ModelRef?>(Defaults.TryGetValue((tenant, kind), out var d) ? d : null);
    }
}
