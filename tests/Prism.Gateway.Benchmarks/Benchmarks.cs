using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Benchmarks;

/// <summary>The time and the allocations of GetChatClientAsync with warm caches (WP-1.4, design 02 section 13: 0.20 ms for resolution and the per-request decorators).</summary>
[MemoryDiagnoser]
public class RequestCostBenchmark
{
    private BenchGateway _gateway = null!;
    private ModelRequest _request = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _gateway = await BenchGateway.StartAsync(new InstantChatClient());
        _request = BenchGateway.Request();
        await _gateway.Gateway.GetChatClientAsync(_request, default); // warm every cache
    }

    [Benchmark]
    public ValueTask<IChatClient> GetChatClientAsync() => _gateway.Gateway.GetChatClientAsync(_request, default);

    [GlobalCleanup]
    public Task CleanupAsync() => _gateway.DisposeAsync().AsTask();
}

/// <summary>The time of a whole chat call outside the provider, in process, with the in-memory store, rate limiting on and redaction off
/// (GW-NFR-PERF-1: at most 2 ms at the 95th percentile). The provider client answers at once, so the call's time is the gateway's overhead;
/// the baseline is the same call on the provider client directly.</summary>
[MemoryDiagnoser]
public class CallOverheadBenchmark
{
    private static readonly ChatMessage[] Messages = [new(ChatRole.User, "Say hello in three words.")];
    private BenchGateway _gateway = null!;
    private InstantChatClient _provider = null!;
    private ModelRequest _request = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _provider = new InstantChatClient();
        _gateway = await BenchGateway.StartAsync(_provider);
        _request = BenchGateway.Request();
        await (await _gateway.Gateway.GetChatClientAsync(_request, default)).GetResponseAsync(Messages);
    }

    [Benchmark(Baseline = true)]
    public Task<ChatResponse> ProviderAlone() => _provider.GetResponseAsync(Messages);

    [Benchmark]
    public async Task<ChatResponse> ChatCallThroughGateway()
    {
        var chat = await _gateway.Gateway.GetChatClientAsync(_request, default); // a consumer asks for a client for each call
        return await chat.GetResponseAsync(Messages);
    }

    [GlobalCleanup]
    public Task CleanupAsync() => _gateway.DisposeAsync().AsTask();
}

/// <summary>The time from an update's arrival at the provider client to its delivery to the consumer (GW-NFR-PERF-2: at most 1 ms at the 95th
/// percentile). One operation is one update; the per-update latency measured inside the call is also printed.</summary>
[MemoryDiagnoser]
public class StreamingLatencyBenchmark
{
    public const int Updates = 50;
    private static readonly ChatMessage[] Messages = [new(ChatRole.User, "Stream please.")];
    private BenchGateway _gateway = null!;
    private InstantChatClient _provider = null!;
    private IChatClient _chat = null!;
    private readonly List<double> _latencies = [];

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _provider = new InstantChatClient(streamedUpdates: Updates);
        _gateway = await BenchGateway.StartAsync(_provider);
        _chat = await _gateway.Gateway.GetChatClientAsync(BenchGateway.Request(), default);
        await StreamAsync();
        _latencies.Clear();
    }

    [Benchmark(OperationsPerInvoke = Updates)]
    public Task StreamAsync() => ReadAsync();

    private async Task ReadAsync()
    {
        var index = 0;
        await foreach (var update in _chat.GetStreamingResponseAsync(Messages))
        {
            if (update.Contents.Count > 0 && update.Contents[0] is TextContent && index < Updates)
            {
                var latency = Stopwatch.GetElapsedTime(_provider.Produced[index], Stopwatch.GetTimestamp());
                if (_latencies.Count < 1_000_000)
                {
                    _latencies.Add(latency.TotalMicroseconds);
                }

                index++;
            }
        }
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        if (_latencies.Count > 0)
        {
            _latencies.Sort();
            var p95 = _latencies[(int)(_latencies.Count * 0.95)];
            Console.WriteLine($"// StreamingLatency per update: p50 {_latencies[_latencies.Count / 2]:F1} µs, p95 {p95:F1} µs over {_latencies.Count} updates (budget 1000 µs)");
        }

        await _gateway.DisposeAsync();
    }
}

/// <summary>What RecordAsync adds to a call with the in-memory ledger (WP-3.3; design 04 section 13 gives handing a record to the recorder 0.03 ms).</summary>
[MemoryDiagnoser]
public class UsageRecordingBenchmark
{
    private BenchGateway _gateway = null!;
    private IUsageRecorder _recorder = null!;
    private UsageRecord _template = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _gateway = await BenchGateway.StartAsync(new InstantChatClient());
        _recorder = _gateway.Services.GetRequiredService<IUsageRecorder>();
        _template = new UsageRecord
        {
            Id = string.Empty, Tenant = "bench-tenant", Kind = ModelKind.Chat, Connection = "scripted", Provider = "scripted", Model = "bench-chat",
            InputTokens = 10, OutputTokens = 5, Cost = 0.0001m, Currency = "USD", PriceVersion = "pv", Outcome = UsageOutcome.Succeeded,
            Attempts = 1, Duration = TimeSpan.FromMilliseconds(3), OccurredAt = DateTimeOffset.UtcNow, Feature = "bench", Lane = ModelLane.Interactive,
        };
    }

    [Benchmark]
    public ValueTask<bool> RecordAsync() => _recorder.RecordAsync(_template with { Id = Guid.CreateVersion7().ToString() }, default);

    [GlobalCleanup]
    public Task CleanupAsync() => _gateway.DisposeAsync().AsTask();
}
