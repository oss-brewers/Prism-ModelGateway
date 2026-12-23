using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Testing.Tests;

[Trait("Category", "Unit")]
public sealed class ScriptedChatClientTests
{
    [Fact]
    public async Task A_script_of_text_tool_calls_and_usage_is_returned_in_order_and_the_requests_can_be_asserted()
    {
        var client = new ScriptedChatClient(ScriptedResponse.WithText("one", 3, 1), ScriptedResponse.WithToolCall("f"));
        (await client.GetResponseAsync("a")).Text.Should().Be("one");
        (await client.GetResponseAsync("b")).Messages.Single().Contents.OfType<FunctionCallContent>().Single().Name.Should().Be("f");
        client.Requests.Select(r => r.LastUserText).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_stream_yields_the_same_content_in_chunks_with_usage_as_UsageContent_on_the_last()
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in new ScriptedChatClient(ScriptedResponse.WithText("abcdefgh", 4, 2) with { ChunkSize = 3 }).GetStreamingResponseAsync("x"))
        {
            updates.Add(u);
        }

        updates.ToChatResponse().Text.Should().Be("abcdefgh");
        updates[^1].Contents.OfType<UsageContent>().Single().Details.OutputTokenCount.Should().Be(2);
        updates[^1].FinishReason.Should().Be(ChatFinishReason.Stop);
    }

    [Fact]
    public async Task A_scripted_failure_throws_and_a_script_that_runs_out_fails_with_the_unexpected_request()
    {
        var client = new ScriptedChatClient(ScriptedResponse.Failing(new ModelUnavailableException("down")));
        await client.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelUnavailableException>();
        (await client.Invoking(c => c.GetResponseAsync("what now?")).Should().ThrowAsync<ScriptExhaustedException>()).Which.Message.Should().Contain("what now?");
    }
}

[Trait("Category", "Unit")]
public sealed class HashEmbeddingGeneratorTests
{
    [Fact]
    public async Task Equal_texts_give_equal_unit_vectors_of_the_dimensions_asked_for_with_usage()
    {
        var generator = new HashEmbeddingGenerator(32);
        var result = await generator.GenerateAsync(["same", "same", "other"], new EmbeddingGenerationOptions { Dimensions = 12 });
        result[0].Vector.ToArray().Should().Equal(result[1].Vector.ToArray());
        result[0].Vector.ToArray().Should().NotEqual(result[2].Vector.ToArray());
        result.Should().OnlyContain(e => e.Vector.Length == 12);
        Math.Sqrt(result[0].Vector.ToArray().Sum(v => v * v)).Should().BeApproximately(1, 1e-5);
        result.Usage!.InputTokenCount.Should().BeGreaterThan(0);
    }
}

[Trait("Category", "Unit")]
public sealed class TestDoublesTests
{
    [Theory]
    [InlineData(UnreachableFailure.Refused, "model.auth_failed")]
    [InlineData(UnreachableFailure.TimedOut, "model.timeout")]
    [InlineData(UnreachableFailure.Unavailable, "model.unavailable")]
    [InlineData(UnreachableFailure.Throttled, "model.rate_limited")]
    public void UnreachableModelProvider_fails_as_each_named_error(UnreachableFailure failure, string code)
    {
        var provider = new UnreachableModelProvider(failure, TimeSpan.FromSeconds(9));
        var exception = provider.Exception();
        exception.Code.Should().Be(code);
        if (failure == UnreachableFailure.Throttled)
        {
            exception.RetryAfter.Should().Be(TimeSpan.FromSeconds(9));
        }
    }

    [Fact]
    public async Task RecordingUsageSink_keeps_batches_fails_and_stalls_on_demand()
    {
        var sink = new RecordingUsageSink();
        var record = new UsageRecord { Id = "1", Tenant = "t", Kind = ModelKind.Chat, Connection = "c", Provider = "p", Model = "m", Outcome = UsageOutcome.Succeeded,
            Attempts = 1, Duration = TimeSpan.Zero, OccurredAt = DateTimeOffset.UnixEpoch, Feature = "f", Lane = ModelLane.Interactive };
        await sink.WriteAsync([record], default);
        sink.Records.Should().ContainSingle();
        sink.Failure = new InvalidOperationException();
        await sink.Invoking(s => s.WriteAsync([record], default).AsTask()).Should().ThrowAsync<InvalidOperationException>();
        sink.Failure = null;
        sink.Stall();
        var stalled = sink.WriteAsync([record], default).AsTask();
        await Task.Delay(20);
        stalled.IsCompleted.Should().BeFalse();
        sink.Release();
        await stalled;
    }

    [Fact]
    public async Task ScriptedReranker_returns_its_script_best_first()
    {
        var response = await new ScriptedReranker([0.2, 0.9, 0.5]).RerankAsync("q", ["a", "b", "c"], null, default);
        response.Results.Select(r => r.Index).Should().Equal(1, 2, 0);
    }

    [Fact]
    public async Task The_fake_clock_of_GatewayTestHost_drives_a_timeout_without_a_real_delay()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Retry:MaxAttempts", "1")
            .WithModel("chat-1", new ScriptedResponse { Text = "late", Delay = TimeSpan.FromMinutes(10) }).BuildAsync();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        var started = DateTime.UtcNow;
        while (!call.IsCompleted)
        {
            host.Time.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5);
        }

        await call.Invoking(c => c).Should().ThrowAsync<ModelTimeoutException>();
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(10), "the fake clock, not the wall clock, ran out the 120 s attempt timeout");
    }
}

[Trait("Category", "Component")]
public sealed class CassetteTests
{
    [Fact]
    public async Task A_recorded_run_replays_with_the_same_responses_whole_and_streamed_and_round_trips_through_its_file_form()
    {
        var cassette = new Cassette();
        var recorder = new RecordingChatClient(new ScriptedChatClient(ScriptedResponse.WithText("first"), ScriptedResponse.WithText("second")), cassette);
        await recorder.GetResponseAsync("question one");
        await foreach (var _ in recorder.GetStreamingResponseAsync("question two"))
        {
        }

        var replay = new ReplayChatClient(Cassette.FromJson(cassette.ToJson()));
        (await replay.GetResponseAsync("question one")).Text.Should().Be("first");
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in replay.GetStreamingResponseAsync("question two"))
        {
            updates.Add(u);
        }

        updates.ToChatResponse().Text.Should().Be("second");
    }

    [Fact]
    public async Task A_changed_request_is_a_miss_with_the_difference_shown()
    {
        var cassette = new Cassette();
        await new RecordingChatClient(new ScriptedChatClient(ScriptedResponse.WithText("x")), cassette).GetResponseAsync("the original question");
        (await new ReplayChatClient(cassette).Invoking(r => r.GetResponseAsync("a different question")).Should().ThrowAsync<CassetteMissException>())
            .Which.Message.Should().Contain("- user: the original question").And.Contain("+ user: a different question");
    }

    [Fact]
    public async Task A_secret_pattern_stops_the_recording_and_the_redactor_runs_first()
    {
        var cassette = new Cassette();
        var recorder = new RecordingChatClient(new ScriptedChatClient(ScriptedResponse.WithText("ok"), ScriptedResponse.WithText("ok")), cassette, new Masker());
        await recorder.GetResponseAsync("my card is 4111");
        cassette.Exchanges.Single().Request.Should().Contain("[masked]").And.NotContain("4111");
        await recorder.Invoking(r => r.GetResponseAsync("use key sk-proj-abcdefghijklmnopqrstuvwxyz")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*secret*");
    }

    [Fact]
    public async Task Recorded_vectors_replay_by_text_and_a_whole_gateway_runs_from_a_cassette()
    {
        var cassette = new Cassette { Embeddings = { ["hello"] = [0.1f, 0.2f] } };
        (await new RecordedEmbeddingGenerator(cassette).GenerateAsync(["hello"])).Single().Vector.ToArray().Should().Equal(0.1f, 0.2f);
        await new RecordingChatClient(new ScriptedChatClient(ScriptedResponse.WithText("from tape")), cassette).GetResponseAsync("hi");
        await using var host = await GatewayTestHost.Create().WithCassette("taped", cassette).BuildAsync();
        (await (await host.ChatAsync("taped")).GetResponseAsync("hi")).Text.Should().Be("from tape");
    }

    private sealed class Masker : IRedactor
    {
        public string Redact(string text, RedactionContext context) => text.Replace("4111", "[masked]", StringComparison.Ordinal);
    }
}
