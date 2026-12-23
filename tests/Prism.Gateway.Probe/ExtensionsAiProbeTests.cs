using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Prism.Gateway.Probe;

/// <summary>One observed behaviour.</summary>
public sealed record ProbeStatement(string Id, string Text, string Observed);

/// <summary>Runs each scenario and returns its statements as data.</summary>
public static class ProbeRunner
{
    public static string Version => typeof(ProbeRunner).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "ExtensionsAiVersion").Value!;

    public static async Task<IReadOnlyList<ProbeStatement>> RunAsync()
    {
        var list = new List<ProbeStatement>();

        // P1: the telemetry decorators take a source name and a content switch set in code.
        var otel = new OpenTelemetryChatClient(new Inner(), NullLogger.Instance, "Probe.Source") { EnableSensitiveData = false };
        var otelEmbed = new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(new InnerEmbed(), NullLogger.Instance, "Probe.Source") { EnableSensitiveData = false };
        list.Add(new("P1", "OpenTelemetryChatClient and OpenTelemetryEmbeddingGenerator take a source name and EnableSensitiveData", $"{otel.EnableSensitiveData}|{otelEmbed.EnableSensitiveData}"));

        // P2: the telemetry decorator reads the provider and the model from the client beneath, and its span is current while that client runs.
        using var listener = new ActivityListener { ShouldListenTo = s => s.Name == "Probe.Source", Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
        ActivitySource.AddActivityListener(listener);
        var inner = new Inner();
        await otel.GetResponseAsync("x");
        list.Add(new("P2", "The span of the attempt is current beneath the decorator and names the model of the metadata", $"{inner.SawSpan ?? Inner.LastSpan}"));

        // P3: assembling updates merges AdditionalProperties; an update with no role, no content and no message id adds them to the response.
        var updates = new[]
        {
            new ChatResponseUpdate(ChatRole.Assistant, "hi") { ResponseId = "r", MessageId = "m" },
            new ChatResponseUpdate { ResponseId = "r", MessageId = "m", FinishReason = ChatFinishReason.Stop },
            new ChatResponseUpdate { ResponseId = "r", AdditionalProperties = new() { ["k"] = "v" } },
        };
        var assembled = updates.ToChatResponse();
        list.Add(new("P3", "An update with no message id puts its AdditionalProperties on the assembled response and adds no message",
            $"{assembled.AdditionalProperties?.ContainsKey("k") == true}|messages={assembled.Messages.Count}"));

        // P4: a streamed response reports its usage as UsageContent, which assembly sums into Usage.
        var withUsage = new[] { new ChatResponseUpdate(ChatRole.Assistant, "a"), new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 2 })] } }.ToChatResponse();
        list.Add(new("P4", "UsageContent in a stream becomes the Usage of the assembled response", $"{withUsage.Usage?.InputTokenCount}|{withUsage.Usage?.OutputTokenCount}"));

        // P5: ChatOptions.Clone copies every member, Reasoning and AdditionalProperties included.
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High }, AdditionalProperties = new() { ["x"] = 1 }, Temperature = 0.5f };
        var clone = options.Clone();
        list.Add(new("P5", "ChatOptions.Clone copies Reasoning and AdditionalProperties as new instances",
            $"{clone.Reasoning?.Effort}|{clone.AdditionalProperties?["x"]}|{!ReferenceEquals(clone.AdditionalProperties, options.AdditionalProperties)}|{clone.Temperature}"));

        // P6: a value put in an AsyncLocal before MoveNextAsync is visible to the iterators beneath it for that step.
        var seen = new List<string?>();
        await using (var e = Outer(Beneath(seen)).GetAsyncEnumerator())
        {
            Local.Value = "step-1";
            await e.MoveNextAsync();
            Local.Value = "step-2";
            await e.MoveNextAsync();
        }

        list.Add(new("P6", "An AsyncLocal set before MoveNextAsync is visible beneath for that step", string.Join(",", seen)));

        // P7: the function-invoking client passes the final response's AdditionalProperties up, and reports the usage of every inner call.
        var fic = new Inner { ToolFirst = true }.AsBuilder().UseFunctionInvocation().Build();
        var final = await fic.GetResponseAsync("x", new ChatOptions { Tools = [AIFunctionFactory.Create(() => "r", "f")] });
        list.Add(new("P7", "A function-invoking client passes the final AdditionalProperties up and sums the usage of every inner call",
            $"{final.AdditionalProperties?.ContainsKey("final") == true}|{final.Usage?.InputTokenCount}"));

        // P8: generated embeddings carry Usage and keep the order of their inputs.
        var embeddings = await new InnerEmbed().GenerateAsync(["a", "bb", "ccc"]);
        list.Add(new("P8", "GeneratedEmbeddings carries Usage and keeps order", $"{embeddings.Usage?.InputTokenCount}|{string.Join(",", embeddings.Select(e => e.Vector.Length))}"));
        return list;
    }

    private static readonly AsyncLocal<string?> Local = new();

    private static async IAsyncEnumerable<int> Outer(IAsyncEnumerable<int> beneath)
    {
        await foreach (var x in beneath)
        {
            yield return x;
        }
    }

    private static async IAsyncEnumerable<int> Beneath(List<string?> seen, [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < 2; i++)
        {
            await Task.Yield();
            seen.Add(Local.Value);
            yield return i;
        }
    }

    private sealed class Inner : IChatClient
    {
        public static string? LastSpan;
        public string? SawSpan;
        public bool ToolFirst;
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var current = Activity.Current;
            LastSpan = SawSpan = current is null ? "none" : $"{current.Source.Name}:{current.GetTagItem("gen_ai.request.model")}";
            _calls++;
            var message = ToolFirst && _calls == 1
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "f")])
                : new ChatMessage(ChatRole.Assistant, "done");
            return Task.FromResult(new ChatResponse(message)
            {
                Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 1 },
                AdditionalProperties = ToolFirst && _calls == 1 ? null : new() { ["final"] = true },
                FinishReason = ChatFinishReason.Stop,
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("probe-provider", null, "probe-model") : null;

        public void Dispose()
        {
        }
    }

    private sealed class InnerEmbed : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(v => new Embedding<float>(new float[v.Length]))) { Usage = new UsageDetails { InputTokenCount = 6 } });

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

[Trait("Category", "Unit")]
public sealed class ExtensionsAiProbeTests
{
    private static async Task<string> Observed(string id) => (await ProbeRunner.RunAsync()).Single(s => s.Id == id).Observed;

    [Fact] public async Task P1_the_telemetry_decorators_take_a_source_name_and_a_content_switch() => (await Observed("P1")).Should().Be("False|False");
    [Fact] public async Task P2_the_span_is_current_beneath_and_names_the_model_of_the_metadata() => (await Observed("P2")).Should().Be("Probe.Source:probe-model");
    [Fact] public async Task P3_an_update_without_a_message_id_puts_its_properties_on_the_response() => (await Observed("P3")).Should().Be("True|messages=1");
    [Fact] public async Task P4_usage_content_becomes_the_usage_of_the_assembled_response() => (await Observed("P4")).Should().Be("3|2");
    [Fact] public async Task P5_clone_copies_reasoning_and_additional_properties() => (await Observed("P5")).Should().Be("High|1|True|0.5");
    [Fact] public async Task P6_an_async_local_set_before_move_next_is_visible_beneath() => (await Observed("P6")).Should().Be("step-1,step-2");
    [Fact] public async Task P7_the_function_invoking_client_passes_properties_and_usage_up() => (await Observed("P7")).Should().Be("True|20");
    [Fact] public async Task P8_generated_embeddings_carry_usage_and_keep_order() => (await Observed("P8")).Should().Be("6|1,2,3");

    [Fact]
    public async Task The_summary_matches_the_record_for_the_pinned_version()
    {
        var actual = (await ProbeRunner.RunAsync()).Select(s => $"{s.Id}\t{s.Observed}\t{s.Text}").ToList();
        var path = Path.Combine(AppContext.BaseDirectory, "results", ProbeRunner.Version, "summary.txt");
        File.Exists(path).Should().BeTrue($"a record for Microsoft.Extensions.AI {ProbeRunner.Version} is committed under results/");
        var recorded = File.ReadAllLines(path).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        actual.Should().Equal(recorded, "a difference means the framework changed: correct the design or log a deviation");
    }
}
