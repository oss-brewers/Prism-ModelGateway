using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

internal static class Chains
{
    private static readonly PropertyInfo Inner = typeof(DelegatingChatClient).GetProperty("InnerClient", BindingFlags.NonPublic | BindingFlags.Instance)!;

    public static List<object> Of(IChatClient client)
    {
        var chain = new List<object>();
        object? current = client;
        while (current is not null)
        {
            chain.Add(current);
            current = current switch
            {
                DelegatingChatClient d => Inner.GetValue(d),
                FallbackChatClient f => f.Models[0],
                _ => null,
            };
        }

        return chain;
    }

    public static async Task<List<object>> CachedAsync(GatewayTestHost host, string model = "chat-1")
    {
        var cache = host.Services.GetRequiredService<ModelClientCache>();
        var settings = await host.Services.GetRequiredService<Tenancy.TenantSettingsProvider>().GetAsync(host.Tenant, default);
        var resolver = host.Services.GetRequiredService<Resolution.RouteResolver>();
        var resolved = await resolver.ResolveAsync(settings, new ModelRef("scripted", model), [], ModelKind.Chat, ModelCapabilities.None, default);
        using var lease = await cache.AcquireChatAsync(host.Tenant, settings, resolved[0], default);
        return Of(lease.Value);
    }
}

/// <summary>A provider stream whose end and cancellation can be observed.</summary>
internal sealed class ObservableStreamClient(int updates) : IChatClient
{
    public bool Disposed { get; private set; }
    public bool Cancelled { get; private set; }
    public bool TokenCancellable { get; private set; }
    public TaskCompletionSource<bool> Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "x")) { FinishReason = ChatFinishReason.Stop });

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        TokenCancellable = cancellationToken.CanBeCanceled;
        using var registration = cancellationToken.Register(() => Cancelled = true);
        try
        {
            for (var i = 0; i < updates; i++)
            {
                if (i == 1)
                {
                    await Gate.Task.WaitAsync(cancellationToken); // the second update waits until the test opens the gate
                }

                yield return new ChatResponseUpdate(ChatRole.Assistant, $"u{i} ") { FinishReason = i == updates - 1 ? ChatFinishReason.Stop : null };
            }
        }
        finally
        {
            Cancelled = cancellationToken.IsCancellationRequested;
            Disposed = true;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

[Trait("Category", "Component")]
public sealed class ChatPipelineOrderTests
{
    [Fact]
    public async Task The_decorators_of_a_full_pipeline_are_in_the_order_of_design_02()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").WithModels(p => p.AddChatModel("chat-2"))
            .WithSetting("RateLimits:Connections:scripted:RequestsPerMinute", "100")
            .WithSetting("Redaction:Outbound", "true")
            .WithGateway(g => g.UseRedactor<UpperRedactor>()).BuildAsync();
        var request = Chains.Of(await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Fallbacks = [new ModelRef("scripted", "chat-2")] }, default));
        request.Select(o => o.GetType().Name).Should().Equal("QuotaChatClient", "FallbackChatClient", "UsageMeteringChatClient");
        var cached = (await Chains.CachedAsync(host)).Select(o => o.GetType().Name).ToList();
        cached.Take(5).Should().Equal("RetryChatClient", "RedactionChatClient", "OpenTelemetryChatClient", "ModelMetadataChatClient", "RateLimitingChatClient");
    }

    [Fact]
    public async Task An_optional_decorator_is_absent_when_unused()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        Chains.Of(await host.ChatAsync("chat-1")).Select(o => o.GetType().Name).Should().Equal("QuotaChatClient", "UsageMeteringChatClient");
        var cached = (await Chains.CachedAsync(host)).Select(o => o.GetType().Name).ToList();
        cached.Should().NotContain("RedactionChatClient").And.NotContain("RateLimitingChatClient").And.NotContain("FallbackChatClient");
        cached.Take(3).Should().Equal("RetryChatClient", "OpenTelemetryChatClient", "ModelMetadataChatClient");
    }

    [Fact]
    public async Task Decorators_4_to_9_are_the_same_instances_for_two_requests_and_1_to_3_are_not()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        var first = await host.ChatAsync("chat-1");
        var second = await host.ChatAsync("chat-1");
        first.Should().NotBeSameAs(second);
        (await Chains.CachedAsync(host))[0].Should().BeSameAs((await Chains.CachedAsync(host))[0]);
        host.Provider.Creates.Should().Be(1);
    }

    internal sealed class UpperRedactor : IRedactor
    {
        public string Redact(string text, RedactionContext context) => text.ToUpperInvariant();
    }
}

[Trait("Category", "Component")]
public sealed class StreamingForwardTests
{
    [Fact]
    public async Task Each_update_leaves_each_decorator_before_the_next_arrives()
    {
        var provider = new ObservableStreamClient(3);
        await using var host = await GatewayTestHost.Create().WithModels(p => p.SetChatClient("live", provider)).BuildAsync();
        var chat = await host.ChatAsync("live");
        await using var enumerator = chat.GetStreamingResponseAsync("hi").GetAsyncEnumerator();
        (await enumerator.MoveNextAsync()).Should().BeTrue();
        enumerator.Current.Text.Should().Be("u0 ", "the first update reached the consumer while the provider still holds the second");
        var next = enumerator.MoveNextAsync().AsTask();
        await Task.Delay(20);
        next.IsCompleted.Should().BeFalse("nothing is buffered ahead of the provider");
        provider.Gate.SetResult(true);
        (await next).Should().BeTrue();
    }

    [Fact]
    public async Task The_text_of_the_updates_equals_the_whole_response()
    {
        const string text = "The quick brown fox jumps over the lazy dog.";
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText(text), ScriptedResponse.WithText(text)).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        var whole = await chat.GetResponseAsync("x");
        var streamed = await chat.GetStreamingResponseAsync("x").ReadAllAsync();
        streamed.ToChatResponse().Text.Should().Be(whole.Text);
        streamed.Count.Should().BeGreaterThan(5);
    }

    [Fact]
    public async Task Cancelling_the_consumer_cancels_the_providers_stream()
    {
        var provider = new ObservableStreamClient(3);
        await using var host = await GatewayTestHost.Create().WithModels(p => p.SetChatClient("live", provider)).BuildAsync();
        using var cts = new CancellationTokenSource();
        var chat = await host.ChatAsync("live");
        var enumerator = chat.GetStreamingResponseAsync("hi", cancellationToken: cts.Token).GetAsyncEnumerator();
        await enumerator.MoveNextAsync();
        var pending = enumerator.MoveNextAsync().AsTask();
        await cts.CancelAsync();
        await pending.Invoking(p => p).Should().ThrowAsync<OperationCanceledException>();
        await enumerator.DisposeAsync();
        provider.TokenCancellable.Should().BeTrue();
        provider.Disposed.Should().BeTrue();
        provider.Cancelled.Should().BeTrue();
    }

    [Fact]
    public async Task A_consumer_that_stops_reading_ends_the_providers_stream()
    {
        var provider = new ObservableStreamClient(3);
        await using var host = await GatewayTestHost.Create().WithModels(p => p.SetChatClient("live", provider)).BuildAsync();
        await foreach (var _ in (await host.ChatAsync("live")).GetStreamingResponseAsync("hi"))
        {
            break;
        }

        provider.Disposed.Should().BeTrue();
        (await host.RecordsAsync()).Single().Outcome.Should().Be(Usage.UsageOutcome.Cancelled);
    }
}

[Trait("Category", "Component")]
public sealed class TruncatedStreamTests
{
    [Fact]
    public async Task A_stream_that_ends_before_its_first_update_is_model_unavailable()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Retry:MaxAttempts", "1")
            .WithModel("chat-1", new ScriptedResponse { Text = "abc", BreakAfterUpdates = 0 }).BuildAsync();
        var act = async () => await (await host.ChatAsync("chat-1")).GetStreamingResponseAsync("x").ReadAllAsync();
        await act.Should().ThrowAsync<ModelUnavailableException>();
    }

    [Fact]
    public async Task One_that_ends_after_it_with_no_finish_reason_is_model_bad_response_and_is_not_silently_completed()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "abcdefgh", ChunkSize = 2, BreakAfterUpdates = 2 }).BuildAsync();
        var received = new List<ChatResponseUpdate>();
        var act = async () =>
        {
            await foreach (var u in (await host.ChatAsync("chat-1")).GetStreamingResponseAsync("x"))
            {
                received.Add(u);
            }
        };
        await act.Should().ThrowAsync<ModelResponseException>();
        received.Should().HaveCount(2, "the updates that arrived stay delivered");
        host.Provider.ChatClient("chat-1").Calls.Should().Be(1, "a cut-off stream is never retried");
        (await host.RecordsAsync()).Single().ErrorCode.Should().Be("model.bad_response");
    }
}

[Trait("Category", "Component")]
public sealed class ConsumerDecoratorTests
{
    [Fact]
    public async Task The_client_can_be_wrapped_with_a_function_invoking_client_and_tools_pass_through()
    {
        var invoked = 0;
        var tool = AIFunctionFactory.Create((string city) => { invoked++; return $"sunny in {city}"; }, "weather");
        await using var host = await GatewayTestHost.Create().WithModel("chat-1",
            ScriptedResponse.WithToolCall("weather", new Dictionary<string, object?> { ["city"] = "Oslo" }),
            ScriptedResponse.WithText("It is sunny.")).BuildAsync();
        var chat = (await host.ChatAsync("chat-1")).AsBuilder().UseFunctionInvocation().Build();
        var options = new ChatOptions { Tools = [tool] };
        var response = await chat.GetResponseAsync("weather?", options);
        response.Text.Should().Be("It is sunny.");
        invoked.Should().Be(1, "the consumer's tool loop ran the tool, not the gateway");
        var requests = host.Provider.ChatClient("chat-1").Requests;
        requests.Should().HaveCount(2);
        requests[0].Options!.Tools!.Single().Name.Should().Be("weather");
        requests[1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Should().ContainSingle();
    }

    [Fact]
    public async Task One_call_in_is_at_most_one_answer_out_and_the_callers_options_are_not_changed()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("one"))
            .WithSetting("Connections:scripted:Parameters:Temperature", "0.1").BuildAsync();
        var options = new ChatOptions { ModelId = "something-else", MaxOutputTokens = 10 };
        var response = await (await host.ChatAsync("chat-1")).GetResponseAsync("x", options);
        response.Messages.Should().ContainSingle();
        options.ModelId.Should().Be("something-else");
        options.Temperature.Should().BeNull();
        host.Provider.ChatClient("chat-1").Requests.Single().Options!.ModelId.Should().BeNull("the model was chosen by the request");
    }

    [Fact]
    public async Task GetService_answers_for_metadata_and_the_resolved_route()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").WithModels(p => p.AddChatModel("chat-2")).BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Fallbacks = [new ModelRef("scripted", "chat-2")] }, default);
        chat.GetService<ChatClientMetadata>()!.DefaultModelId.Should().Be("chat-1");
        chat.GetService<ResolvedRoute>()!.Models.Should().HaveCount(2);
    }

    [Fact]
    public async Task Disposing_the_client_does_nothing_and_it_serves_concurrent_calls()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        chat.Dispose();
        var answers = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => chat.GetResponseAsync("x")));
        answers.Should().OnlyContain(a => a.Text == "ok");
    }

    [Fact]
    public async Task An_exception_a_provider_let_through_is_wrapped_in_model_bad_response()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.Failing(new InvalidOperationException("sdk bug"))).BuildAsync();
        var act = async () => await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        (await act.Should().ThrowAsync<ModelResponseException>()).Which.InnerException.Should().BeOfType<InvalidOperationException>();
    }
}

[Trait("Category", "Unit")]
public sealed class ModelParameterTests
{
    private static async Task<ChatOptions> SentOptions(Action<GatewayTestHost.Builder> configure, ChatOptions? caller, ModelCapabilities capabilities = ModelCapabilities.Streaming)
    {
        var builder = GatewayTestHost.Create().WithModels(p => p.AddChatModel("chat-1", new ScriptedChatClient(ScriptedResponse.WithText("x")), capabilities));
        configure(builder);
        await using var host = await builder.BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x", caller);
        return host.Provider.ChatClient("chat-1").Requests.Single().Options ?? new ChatOptions();
    }

    [Fact]
    public async Task Each_parameter_reaches_the_provider()
    {
        var sent = await SentOptions(b => b
            .WithSetting("Catalogue:scripted/chat-1:Parameters:Temperature", "0.2")
            .WithSetting("Catalogue:scripted/chat-1:Parameters:TopP", "0.9")
            .WithSetting("Catalogue:scripted/chat-1:Parameters:MaxOutputTokens", "300")
            .WithSetting("Catalogue:scripted/chat-1:Parameters:Seed", "7")
            .WithSetting("Catalogue:scripted/chat-1:Parameters:StopSequences:0", "END"), null);
        (sent.Temperature, sent.TopP, sent.MaxOutputTokens, sent.Seed).Should().Be((0.2f, 0.9f, 300, 7L));
        sent.StopSequences.Should().Equal("END");
    }

    [Fact]
    public async Task A_callers_value_wins_over_the_models_which_wins_over_the_connections()
    {
        Action<GatewayTestHost.Builder> both = b => b.WithSetting("Catalogue:scripted/chat-1:Parameters:Temperature", "0.5")
            .WithSetting("Connections:scripted:Parameters:Temperature", "0.9").WithSetting("Connections:scripted:Parameters:TopP", "0.3");
        var noCaller = await SentOptions(both, null);
        noCaller.Temperature.Should().Be(0.5f);
        noCaller.TopP.Should().Be(0.3f);
        (await SentOptions(both, new ChatOptions { Temperature = 0.1f })).Temperature.Should().Be(0.1f);
    }

    [Fact]
    public async Task Additional_reaches_AdditionalProperties_and_the_caller_wins_by_name()
    {
        var sent = await SentOptions(b => b.WithSetting("Connections:scripted:Parameters:Additional:service_tier", "\"flex\"")
            .WithSetting("Connections:scripted:Parameters:Additional:top_k", "40"), new ChatOptions { AdditionalProperties = new() { ["top_k"] = 5 } });
        ((JsonElement)sent.AdditionalProperties!["service_tier"]!).GetString().Should().Be("flex");
        sent.AdditionalProperties["top_k"].Should().Be(5);
    }

    [Fact]
    public async Task A_reasoning_effort_on_a_model_without_reasoning_is_dropped()
    {
        var caller = new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High } };
        (await SentOptions(_ => { }, caller)).Reasoning.Should().BeNull();
        caller.Reasoning.Should().NotBeNull("the caller's options are not mutated");
        (await SentOptions(_ => { }, caller, ModelCapabilities.Reasoning)).Reasoning!.Effort.Should().Be(ReasoningEffort.High);
    }

    [Fact]
    public void Where_there_is_nothing_to_merge_the_callers_instance_is_passed_on()
    {
        var defaults = ParameterDefaults.None(new ModelDescriptor(new ModelRef("c", "m"), ModelKind.Chat, ModelCapabilities.None));
        var options = new ChatOptions { Temperature = 0.4f };
        defaults.Apply(options).Should().BeSameAs(options);
    }
}

[Trait("Category", "Component")]
public sealed class CapabilityCheckTests
{
    public static TheoryData<string, ModelCapabilities> Rows => new()
    {
        { "tools", ModelCapabilities.Tools },
        { "parallel", ModelCapabilities.ParallelToolCalls },
        { "schema", ModelCapabilities.StructuredOutput },
        { "image", ModelCapabilities.ImageInput },
        { "file", ModelCapabilities.FileInput },
        { "cache", ModelCapabilities.PromptCaching },
    };

    private static (IList<ChatMessage> Messages, ChatOptions Options) CallFor(string row)
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "x") };
        var options = new ChatOptions();
        switch (row)
        {
            case "tools": options.Tools = [AIFunctionFactory.Create(() => 1, "f")]; break;
            case "parallel": options.AllowMultipleToolCalls = true; break;
            case "schema": options.ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse("""{"type":"object"}""").RootElement, "s"); break;
            case "image": messages[0].Contents.Add(new DataContent(new byte[] { 1, 2 }, "image/png")); break;
            case "file": messages[0].Contents.Add(new DataContent(new byte[] { 1, 2 }, "application/pdf")); break;
            case "cache": options.AdditionalProperties = new() { [GatewayKeys.PromptCacheHint] = true }; break;
        }

        return (messages, options);
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Each_row_of_the_table_is_refused_before_the_provider_is_called(string row, ModelCapabilities capability)
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddChatModel("plain", capabilities: ModelCapabilities.Streaming)).BuildAsync();
        var (messages, options) = CallFor(row);
        var act = async () => await (await host.ChatAsync("plain")).GetResponseAsync(messages, options);
        (await act.Should().ThrowAsync<ModelCapabilityException>()).Which.Capability.Should().Be(capability);
        host.Provider.ChatClient("plain").Calls.Should().Be(0);
        (await host.RecordsAsync()).Should().BeEmpty("no provider was reached");
    }

    [Fact]
    public async Task A_streamed_call_on_a_model_that_does_not_stream_is_refused()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddChatModel("whole-only", capabilities: ModelCapabilities.None)).BuildAsync();
        var act = async () => await (await host.ChatAsync("whole-only")).GetStreamingResponseAsync("x").ReadAllAsync();
        (await act.Should().ThrowAsync<ModelCapabilityException>()).Which.Capability.Should().Be(ModelCapabilities.Streaming);
    }

    [Fact]
    public async Task A_fallback_that_lacks_the_capability_is_skipped_and_when_none_can_serve_the_refusal_names_the_first()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p =>
        {
            p.AddChatModel("plain", capabilities: ModelCapabilities.None);
            p.AddChatModel("tooled", new ScriptedChatClient(ScriptedResponse.WithText("ok")), ModelCapabilities.Tools);
            p.AddChatModel("plain-2", capabilities: ModelCapabilities.None);
        }).BuildAsync();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => 1, "f")] };
        var routed = await host.Gateway.GetChatClientAsync(host.Request("plain") with { Fallbacks = [new ModelRef("scripted", "tooled")] }, default);
        var response = await routed.GetResponseAsync("x", options);
        response.GetGatewayUsage()!.Model.Model.Should().Be("tooled");
        response.GetGatewayUsage()!.FailedOver.Should().Equal(new ModelRef("scripted", "plain"));
        var none = await host.Gateway.GetChatClientAsync(host.Request("plain") with { Fallbacks = [new ModelRef("scripted", "plain-2")] }, default);
        (await none.Invoking(c => c.GetResponseAsync("x", options)).Should().ThrowAsync<ModelCapabilityException>()).Which.Model!.Value.Model.Should().Be("plain");
    }

    [Fact]
    public async Task An_embedding_size_the_model_cannot_produce_is_refused()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddEmbeddingModel("embed-1", 16)).BuildAsync();
        var generator = await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1"), default);
        await generator.Invoking(g => g.GenerateAsync(["x"], new EmbeddingGenerationOptions { Dimensions = 8 })).Should().ThrowAsync<ModelCapabilityException>();
        (await generator.GenerateAsync(["x"], new EmbeddingGenerationOptions { Dimensions = 16 })).Single().Vector.Length.Should().Be(16);
    }
}
