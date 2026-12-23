using Microsoft.Extensions.AI;
using Prism.Gateway.Providers;
using Prism.Gateway.Storage;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Conformance.Tests;

/// <summary>Each suite fails a deliberately broken implementation (design 10, section 7).</summary>
[Trait("Category", "Conformance")]
public sealed class ConformanceKitSelfTests
{
    private static async Task ShouldFail(Func<Task> suiteCase, string because) =>
        (await Record.ExceptionAsync(suiteCase)).Should().NotBeNull(because);

    [Fact]
    public Task The_chat_suite_fails_a_provider_that_lets_an_sdk_exception_escape() =>
        ShouldFail(() => new BrokenChat(c => new EscapingClient(c)).Each_row_of_the_error_table_maps_to_its_exception_and_no_sdk_exception_escapes(), "an SDK exception escaped");

    [Fact]
    public Task The_chat_suite_fails_a_provider_that_retries() =>
        ShouldFail(() => new BrokenChat(c => new RetryingClient(c)).Retries_are_off_one_failed_request_is_one_request(), "the provider retried");

    [Fact]
    public Task The_chat_suite_fails_a_provider_that_completes_a_broken_stream_silently() =>
        ShouldFail(() => new BrokenChat(c => c, conform: false).A_broken_stream_is_unavailable_before_its_first_update_and_bad_response_after_it(), "a cut-off stream looked complete");

    [Fact]
    public Task The_chat_suite_fails_a_provider_that_reports_cache_counts_outside_the_input_count() =>
        ShouldFail(() => new BrokenChat(c => new CacheOutsideInputClient(c)).Usage_is_in_one_form_cache_counts_within_the_input_and_reasoning_within_the_output(), "cache counts were added to the input");

    [Fact]
    public Task The_embedding_suite_fails_a_generator_that_returns_vectors_out_of_order() =>
        ShouldFail(() => new BrokenEmbedding(new ReversingGenerator(16)).One_vector_for_each_input_in_order_with_the_declared_dimensions_and_usage(), "the vectors were out of order");

    [Fact]
    public Task The_embedding_suite_fails_a_generator_of_the_wrong_size() =>
        ShouldFail(() => new BrokenEmbedding(new HashEmbeddingGenerator(8)).One_vector_for_each_input_in_order_with_the_declared_dimensions_and_usage(), "the vectors had the wrong size");

    [Fact]
    public Task The_reranking_suite_fails_a_reranker_whose_scores_rise() =>
        ShouldFail(() => new BrokenRerank().Results_come_best_first_with_valid_indexes_at_most_topN_and_scores_that_do_not_rise(), "the scores rose down the list");

    [Fact]
    public Task The_store_suite_fails_a_ledger_that_counts_a_duplicate_twice() =>
        ShouldFail(() => new BrokenStores(s => s with { Ledger = new DuplicateCountingLedger(s.Ledger) }).A_record_appended_twice_is_counted_once(), "a duplicate was counted twice");

    [Fact]
    public Task The_store_suite_fails_a_settings_store_that_accepts_a_stale_version() =>
        ShouldFail(() => new BrokenStores(s => s with { Settings = new StaleAcceptingSettings(s.Settings) }).Settings_versions_rise_by_one_and_a_stale_write_is_refused(), "a stale write was accepted");

    [Fact]
    public Task The_tenancy_suite_fails_a_store_that_ignores_the_tenant() =>
        ShouldFail(() => new BrokenTenancy().Reads_with_tenant_As_argument_return_nothing_of_tenant_B(), "the store ignored the tenant");

    private sealed class BrokenChat(Func<IChatClient, IChatClient> wrap, bool conform = true) : ChatModelConformance
    {
        private ScriptedChatClient? _client;

        protected override IChatModelProvider CreateProvider()
        {
            var provider = new ScriptedModelProvider();
            _client = provider.AddChatModel(ModelName);
            return new WrappingProvider(provider, wrap, conform ? null : _client);
        }

        protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new ScriptedConformanceBackend(_client!);
    }

    private sealed class WrappingProvider(ScriptedModelProvider inner, Func<IChatClient, IChatClient> wrap, IChatClient? raw) : IChatModelProvider
    {
        public string Id => inner.Id;
        public IReadOnlySet<ModelKind> Kinds => inner.Kinds;
        public ConnectionSchema Schema => inner.Schema;
        public IReadOnlyList<ModelDescriptor> DescribeKnownModels(string connection) => inner.DescribeKnownModels(connection);
        public ValueTask<ModelDescriptor?> DescribeAsync(ConnectionContext connection, string model, CancellationToken ct) => inner.DescribeAsync(connection, model, ct);
        public ValueTask<IReadOnlyList<string>> ListModelsAsync(ConnectionContext connection, CancellationToken ct) => inner.ListModelsAsync(connection, ct);
        public ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, CancellationToken ct) => inner.CheckAsync(connection, ct);
        public IChatClient CreateChatClient(ConnectionContext connection, ModelDescriptor model) => wrap(raw ?? inner.CreateChatClient(connection, model));
    }

    private sealed class EscapingClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            try
            {
                return await base.GetResponseAsync(messages, options, cancellationToken);
            }
            catch (ModelException ex)
            {
                throw new HttpRequestException("raw SDK failure", ex);
            }
        }
    }

    private sealed class RetryingClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            try
            {
                return await base.GetResponseAsync(messages, options, cancellationToken);
            }
            catch (ModelUnavailableException)
            {
                try
                {
                    return await base.GetResponseAsync(messages, options, cancellationToken);
                }
                catch (ScriptExhaustedException)
                {
                    throw new ModelUnavailableException("still down");
                }
            }
        }
    }

    private sealed class CacheOutsideInputClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            response.Usage!.InputTokenCount -= response.Usage.CachedInputTokenCount;
            return response;
        }
    }

    private sealed class BrokenEmbedding(IEmbeddingGenerator<string, Embedding<float>> generator) : EmbeddingModelConformance
    {
        protected override IEmbeddingModelProvider CreateProvider()
        {
            var provider = new ScriptedModelProvider();
            provider.AddEmbeddingModel(ModelName, Dimensions, generator);
            return provider;
        }

        protected override (HttpMessageHandler Transport, Func<int> Requests) CreateTransport() => (new HttpClientHandler(), () => 0);
    }

    private sealed class ReversingGenerator(int dimensions) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly HashEmbeddingGenerator _inner = new(dimensions);

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var result = await _inner.GenerateAsync(values, options, cancellationToken);
            return new GeneratedEmbeddings<Embedding<float>>(result.Reverse()) { Usage = result.Usage };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class BrokenRerank : RerankModelConformance
    {
        protected override IReranker CreateReranker() => new RisingReranker();

        private sealed class RisingReranker : IReranker
        {
            public ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct) =>
                ValueTask.FromResult(new RerankResponse { Results = documents.Select((_, i) => new RerankResult(i, i)).Take(topN ?? documents.Count).ToList() });
        }
    }

    private sealed class BrokenStores(Func<StoreSet, StoreSet> breakIt) : StoreConformance
    {
        protected override async ValueTask<StoreSet> CreateStoresAsync() => breakIt(await InMemory.Stores());
    }

    private sealed class BrokenTenancy : TenancyConformance
    {
        protected override async ValueTask<StoreSet> CreateStoresAsync()
        {
            var stores = await InMemory.Stores();
            return stores with { Ledger = new TenantIgnoringLedger(stores.Ledger) };
        }
    }

    private class LedgerWrapper(IUsageLedger inner) : IUsageLedger
    {
        public virtual ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct) => inner.AppendAsync(tenant, records, ct);
        public virtual ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct) => inner.QueryAsync(tenant, query, ct);
        public virtual ValueTask<IReadOnlyList<UsageSum>> SumAsync(string tenant, UsageSumQuery query, CancellationToken ct) => inner.SumAsync(tenant, query, ct);
        public ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct) => inner.RemoveTagsAsync(tenant, filter, ct);
        public ValueTask<UsageRemoval> PurgeAsync(string tenant, DateTimeOffset recordsBefore, DateOnly dailyBefore, CancellationToken ct) => inner.PurgeAsync(tenant, recordsBefore, dailyBefore, ct);
        public ValueTask<UsageRemoval> DeleteTenantAsync(string tenant, CancellationToken ct) => inner.DeleteTenantAsync(tenant, ct);
        public ValueTask ExportTenantAsync(string tenant, TenantExportWriter writer, CancellationToken ct) => inner.ExportTenantAsync(tenant, writer, ct);
    }

    private sealed class DuplicateCountingLedger(IUsageLedger inner) : LedgerWrapper(inner)
    {
        private readonly IUsageLedger _inner = inner;

        public override async ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct)
        {
            var result = await _inner.AppendAsync(tenant, records.Select(r => r with { Id = Guid.NewGuid().ToString() }).ToList(), ct);
            return result;
        }
    }

    private sealed class TenantIgnoringLedger(IUsageLedger inner) : LedgerWrapper(inner)
    {
        private readonly List<UsageRecord> _all = [];

        public override async ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct)
        {
            lock (_all)
            {
                _all.AddRange(records);
            }

            return await base.AppendAsync(tenant, records, ct);
        }

        public override ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct)
        {
            lock (_all)
            {
                return ValueTask.FromResult(new UsagePage(_all.Where(query.Filter.Matches).ToList(), null));
            }
        }
    }

    private sealed class StaleAcceptingSettings(ITenantSettingsStore inner) : ITenantSettingsStore
    {
        public ValueTask<TenantSettingsVersion?> GetAsync(string tenant, int? version, CancellationToken ct) => inner.GetAsync(tenant, version, ct);

        public async ValueTask<TenantSettingsVersion> UpdateAsync(string tenant, TenantModelSettings settings, int expectedVersion, string changedBy, CancellationToken ct)
        {
            var current = (await inner.GetAsync(tenant, null, ct))?.Version ?? 0;
            return await inner.UpdateAsync(tenant, settings, current, changedBy, ct);
        }

        public ValueTask<IReadOnlyList<TenantSettingsVersionInfo>> ListVersionsAsync(string tenant, int limit, CancellationToken ct) => inner.ListVersionsAsync(tenant, limit, ct);
        public ValueTask<int> DeleteAsync(string tenant, CancellationToken ct) => inner.DeleteAsync(tenant, ct);
    }
}
