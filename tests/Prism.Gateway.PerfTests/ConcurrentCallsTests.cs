using System.Diagnostics;

namespace Prism.Gateway.PerfTests;

/// <summary>GW-NFR-PERF-3: a thousand concurrent calls waiting on their providers hold no thread each, and leave no memory behind.</summary>
[Trait("Category", "Perf")]
public sealed class ConcurrentCallsTests(ITestOutputHelper output)
{
    private const int Calls = 1_000;
    private static readonly TimeSpan ProviderDelay = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task A_thousand_concurrent_calls_complete_without_a_thread_each_and_memory_returns_to_baseline()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new DelayedChatClient(ProviderDelay);
        await using var gateway = await PerfGateway.StartAsync(new Dictionary<string, Microsoft.Extensions.AI.IChatClient> { ["slow-chat"] = provider });

        // Warm up: the first calls build the pipeline, caches and timers.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => gateway.ChatAsync("perf-tenant", "slow-chat", ct)));
        var baselineMemory = Settle();
        var startThreads = ThreadPool.ThreadCount;

        var maxThreads = startThreads;
        using var sampling = new CancellationTokenSource();
        var sampler = new Thread(() =>
        {
            while (!sampling.IsCancellationRequested)
            {
                maxThreads = Math.Max(maxThreads, ThreadPool.ThreadCount);
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        sampler.Start();

        var watch = Stopwatch.StartNew();
        var responses = await Task.WhenAll(Enumerable.Range(0, Calls).Select(_ => gateway.ChatAsync("perf-tenant", "slow-chat", ct)));
        watch.Stop();
        await sampling.CancelAsync();
        sampler.Join();

        var completed = responses.Count(r => r.Text == "ok");
        responses = null;
        var afterMemory = Settle();
        output.WriteLine(
            $"{completed} calls in {watch.Elapsed.TotalMilliseconds:F0} ms; pool threads {startThreads} at start, {maxThreads} at most; managed heap {baselineMemory / 1024} KiB before, {afterMemory / 1024} KiB after");

        completed.Should().Be(Calls);
        // Serially the calls would take 200 s; concurrently they take the provider delay plus the gateway's work.
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        maxThreads.Should().BeLessThan((2 * startThreads) + 16, "a call waiting on its provider must not hold a thread");
        (afterMemory - baselineMemory).Should().BeLessThan(32L * 1024 * 1024, "memory returns near its baseline once the calls are over");
    }

    private static long Settle()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
