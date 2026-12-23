using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Testing;
using Prism.Gateway.Tokens;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

[Trait("Category", "Unit")]
public sealed class BatchingEmbeddingGeneratorTests
{
    private static async Task<(GeneratedEmbeddings<Embedding<float>> Result, HashEmbeddingGenerator Generator)> Embed(int count, int maxTokens = 100_000, Func<int, string>? text = null)
    {
        var generator = new HashEmbeddingGenerator(8);
        var batching = new BatchingEmbeddingGenerator(generator, 128, maxTokens, 4, ApproximateTokenCounter.Instance);
        var inputs = Enumerable.Range(0, count).Select(text ?? (i => $"input {i}")).ToList();
        return (await batching.GenerateAsync(inputs), generator);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(128, 1)]
    [InlineData(129, 2)]
    [InlineData(1000, 8)]
    public async Task Inputs_are_split_into_batches_of_at_most_128(int count, int batches)
    {
        var (result, generator) = await Embed(count);
        result.Should().HaveCount(count);
        generator.Calls.Should().Be(batches);
        generator.BatchSizes.Should().OnlyContain(b => b <= 128);
    }

    [Fact]
    public void The_token_limit_splits_before_the_input_limit_where_it_binds()
    {
        var inputs = Enumerable.Range(0, 10).Select(_ => new string('x', 400)).ToList(); // 100 tokens each
        BatchingEmbeddingGenerator.Plan(inputs, 128, 250, ApproximateTokenCounter.Instance).Select(p => p.Count).Should().Equal(2, 2, 2, 2, 2);
    }

    [Fact]
    public void One_oversized_input_is_sent_alone()
    {
        var inputs = new List<string> { "a", new string('x', 4000), "b" };
        BatchingEmbeddingGenerator.Plan(inputs, 128, 100, ApproximateTokenCounter.Instance).Should().Equal((0, 1), (1, 1), (2, 1));
    }

    [Fact]
    public async Task Order_is_kept_across_concurrent_batches()
    {
        var (result, _) = await Embed(600);
        for (var i = 0; i < 600; i += 97)
        {
            result[i].Vector.ToArray().Should().Equal(HashEmbeddingGenerator.Vector($"input {i}", 8));
        }
    }

    [Fact]
    public async Task A_failed_batch_fails_the_request()
    {
        var generator = new HashEmbeddingGenerator(8) { FailNext = new ModelUnavailableException("503") };
        var batching = new BatchingEmbeddingGenerator(generator, 2, 100_000, 1, ApproximateTokenCounter.Instance);
        await batching.Invoking(b => b.GenerateAsync(["a", "b", "c"])).Should().ThrowAsync<ModelUnavailableException>();
    }

    [Fact]
    public async Task Usage_is_the_sum_of_the_batches()
    {
        var (result, _) = await Embed(300, text: _ => "abcd"); // one token each
        result.Usage!.InputTokenCount.Should().Be(300);
    }
}

[Trait("Category", "Component")]
public sealed class EmbeddingNoFallbackTests
{
    [Fact]
    public async Task The_pipeline_holds_no_fallback_decorator_and_a_request_with_fallbacks_is_refused()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddEmbeddingModel("embed-1", 8); p.AddEmbeddingModel("embed-2", 8); }).BuildAsync();
        var generator = await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1"), default);
        generator.Should().BeOfType<QuotaEmbeddingGenerator>();
        await host.Invoking(h => h.Gateway.GetEmbeddingGeneratorAsync(h.Request("embed-1") with { Fallbacks = [new ModelRef("scripted", "embed-2")] }, default).AsTask())
            .Should().ThrowAsync<ArgumentException>().WithMessage("*fallbacks*");
    }

    [Fact]
    public async Task A_route_with_two_embedding_models_is_invalid_configuration()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddEmbeddingModel("embed-1", 8); p.AddEmbeddingModel("embed-2", 8); })
            .WithSetting("Routes:vectors:0", "scripted/embed-1").WithSetting("Routes:vectors:1", "scripted/embed-2").BuildAsync();
        await host.Invoking(h => h.Gateway.GetEmbeddingGeneratorAsync(h.Request("x") with { Target = new ModelTarget.Route("vectors") }, default).AsTask())
            .Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*exactly one*");
    }

    [Fact]
    public async Task A_failed_embedding_call_surfaces_its_error_and_tries_no_other_model()
    {
        var failing = new HashEmbeddingGenerator(8) { FailNext = new ModelRequestException("too long") };
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddEmbeddingModel("embed-1", 8, failing)).BuildAsync();
        var generator = await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1"), default);
        await generator.Invoking(g => g.GenerateAsync(["x"])).Should().ThrowAsync<ModelRequestException>();
        failing.Calls.Should().Be(1);
    }

    [Fact]
    public async Task An_embedding_call_carries_its_usage_and_one_record()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddEmbeddingModel("embed-1", 8)).WithSetting("Connections:scripted:EmbeddingBatch:MaxInputs", "2").BuildAsync();
        var generator = await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1"), default);
        var result = await generator.GenerateAsync(["abcd", "abcd", "abcd", "abcd", "abcd"]);
        result.GetGatewayUsage()!.InputTokens.Should().Be(5);
        var record = (await host.RecordsAsync()).Should().ContainSingle().Which;
        record.Kind.Should().Be(ModelKind.Embedding);
        record.InputTokens.Should().Be(5);
    }

    [Fact]
    public async Task An_empty_input_list_is_refused_before_a_provider_is_called()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddEmbeddingModel("embed-1", 8)).BuildAsync();
        var generator = await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1"), default);
        await generator.Invoking(g => g.GenerateAsync([])).Should().ThrowAsync<ModelRequestException>();
    }
}

[Trait("Category", "Component")]
public sealed class RerankPipelineTests
{
    [Fact]
    public async Task A_reranker_is_obtained_and_results_come_best_first_at_most_topN()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddRerankModel("rerank-1", new ScriptedReranker([0.1, 0.9, 0.5]))).BuildAsync();
        var reranker = await host.Gateway.GetRerankerAsync(host.Request("rerank-1"), default);
        var response = await reranker.RerankAsync("q", ["a", "b", "c"], 2, default);
        response.Results.Select(r => r.Index).Should().Equal(1, 2);
        response.GatewayUsage!.Model.Model.Should().Be("rerank-1");
        (await host.RecordsAsync()).Single().Units.Should().Be(3);
    }

    [Fact]
    public async Task A_transient_failure_is_retried()
    {
        var reranker = new FlakyReranker();
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddRerankModel("rerank-1", reranker))
            .WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0))).BuildAsync();
        var client = await host.Gateway.GetRerankerAsync(host.Request("rerank-1"), default);
        (await host.Time.Drive(client.RerankAsync("q", ["a"], null, default).AsTask())).Results.Should().ContainSingle();
        reranker.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_model_of_another_kind_is_refused()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        await host.Invoking(h => h.Gateway.GetRerankerAsync(h.Request("chat-1"), default).AsTask()).Should().ThrowAsync<ModelCapabilityException>().WithMessage("*not a Rerank model*");
    }

    private sealed class FlakyReranker : IReranker
    {
        public int Calls;

        public ValueTask<RerankResponse> RerankAsync(string query, IReadOnlyList<string> documents, int? topN, CancellationToken ct) =>
            Interlocked.Increment(ref Calls) == 1
                ? throw new ModelUnavailableException("503")
                : ValueTask.FromResult(new RerankResponse { Results = [new RerankResult(0, 1)] });
    }
}

[Trait("Category", "Unit")]
public sealed class TokenCounterTests
{
    [Fact]
    public void The_approximate_count_of_text_messages_and_tool_declarations_follows_its_rule()
    {
        var counter = ApproximateTokenCounter.Instance;
        counter.IsApproximate.Should().BeTrue();
        counter.Count("abcdefgh").Should().Be(2);
        counter.Count("abcdefghi").Should().Be(3);
        counter.Count([new ChatMessage(ChatRole.User, "abcd"), new ChatMessage(ChatRole.Assistant, "abcd")]).Should().Be(2 * (4 + 1));
        var tool = AIFunctionFactory.Create((string city) => city, "weather", "Gets the weather");
        counter.Count([], new ChatOptions { Tools = [tool] }).Should().BeGreaterThan(counter.Count("weather"));
    }

    [Fact]
    public async Task An_unknown_tokenizer_falls_to_the_approximate_counter_and_a_hosts_counter_is_used()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddChatModel("a", tokenizerId: "custom"); p.AddChatModel("b", tokenizerId: "unknown"); })
            .WithServices(s => s.AddSingleton<ITokenCounterProvider>(new CustomProvider())).BuildAsync();
        var a = await host.Catalogue.DescribeAsync(host.Tenant, new ModelRef("scripted", "a"), default);
        var b = await host.Catalogue.DescribeAsync(host.Tenant, new ModelRef("scripted", "b"), default);
        host.Catalogue.GetTokenCounter(a).Should().BeOfType<FixedCounter>();
        host.Catalogue.GetTokenCounter(b).Should().BeSameAs(ApproximateTokenCounter.Instance);
    }

    [Fact]
    public async Task The_core_works_with_the_tokenizers_package_absent()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddChatModel("a", tokenizerId: "o200k_base")).BuildAsync();
        var a = await host.Catalogue.DescribeAsync(host.Tenant, new ModelRef("scripted", "a"), default);
        host.Catalogue.GetTokenCounter(a).IsApproximate.Should().BeTrue();
    }

    private sealed class CustomProvider : ITokenCounterProvider
    {
        public ITokenCounter? GetCounter(string tokenizerId) => tokenizerId == "custom" ? new FixedCounter() : null;
    }

    private sealed class FixedCounter : ITokenCounter
    {
        public bool IsApproximate => false;
        public int Count(string text) => 1;
        public int Count(IEnumerable<ChatMessage> messages, ChatOptions? options = null) => 1;
    }
}
