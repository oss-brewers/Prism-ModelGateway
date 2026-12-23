using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Storage;

namespace Prism.Gateway.PerfTests;

/// <summary>GW-NFR-SCL-2: a tenant that runs at its rate limit and past its quota does not slow a quiet tenant by more than ten percent at p95.</summary>
/// <remarks>The quiet tenant's overhead is the call's duration less the time spent in its provider, which answers at once. The quiet and
/// noisy phases are interleaved in rounds, so drift on the machine (frequency scaling, other processes) falls on both alike. The noisy
/// tenants pause a millisecond between calls: the test is about the gateway sharing its state fairly, not about a saturated CPU.</remarks>
[Trait("Category", "Perf")]
public sealed class TenantFairnessLoadTests(ITestOutputHelper output)
{
    private const string Quiet = "quiet-tenant";
    private const string RateLimited = "noisy-rate-tenant";
    private const string OverQuota = "noisy-quota-tenant";
    private const int Rounds = 10;
    private const int CallsPerPhase = 1_000;
    private const int NoisyWorkersPerTenant = 4;
    private static readonly TimeSpan AbsoluteTolerance = TimeSpan.FromMilliseconds(0.2);

    [Fact]
    public async Task A_quiet_tenants_p95_overhead_stays_within_ten_percent_while_another_runs_at_its_rate_limit_and_quota()
    {
        var ct = TestContext.Current.CancellationToken;
        var quietProvider = new DelayedChatClient();
        var noisyProvider = new DelayedChatClient();
        await using var gateway = await PerfGateway.StartAsync(new Dictionary<string, IChatClient>
        {
            ["quiet-chat"] = quietProvider,
            ["noisy-chat"] = noisyProvider,
        });

        // One noisy tenant is held to 6 requests a minute; the other has a daily quota that ten calls exhaust.
        var settings = gateway.Services.GetRequiredService<ITenantSettingsStore>();
        await settings.UpdateAsync(RateLimited, new TenantModelSettings
        {
            RateLimits = new Dictionary<string, ConnectionRateLimit> { ["scripted"] = new(6, null) },
        }, 0, "perf", ct);
        await gateway.Services.GetRequiredService<IQuotaStore>().SetLimitsAsync(OverQuota, new TenantQuotas { TokensPerDay = 150 }, "perf", ct);

        var noise = new Noise();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = Enumerable.Range(0, NoisyWorkersPerTenant)
            .SelectMany(_ => new[] { RunNoisyAsync(gateway, RateLimited, noise, stop.Token), RunNoisyAsync(gateway, OverQuota, noise, stop.Token) })
            .ToArray();

        var alone = new List<double>(Rounds * CallsPerPhase);
        var loaded = new List<double>(Rounds * CallsPerPhase);
        try
        {
            await MeasureAsync(gateway, quietProvider, 1_000, null, ct); // warm up
            for (var round = 0; round < Rounds; round++)
            {
                noise.On = false;
                await Task.Delay(50, ct);
                await MeasureAsync(gateway, quietProvider, CallsPerPhase, alone, ct);
                noise.On = true;
                await Task.Delay(50, ct);
                await MeasureAsync(gateway, quietProvider, CallsPerPhase, loaded, ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(workers);
        }

        var p95Alone = Percentile(alone, 0.95);
        var p95Loaded = Percentile(loaded, 0.95);
        var allowed = (p95Alone * 1.10) + AbsoluteTolerance.TotalMilliseconds;
        output.WriteLine($"quiet tenant overhead p50 {Percentile(alone, 0.5):F3} ms alone, {Percentile(loaded, 0.5):F3} ms loaded; " +
            $"p95 {p95Alone:F3} ms alone, {p95Loaded:F3} ms loaded (allowed {allowed:F3} ms)");
        output.WriteLine($"noisy tenants: {noise.Succeeded} calls answered, {noise.Throttled} throttled, {noise.OverQuota} over quota, {noise.Other} other failures");

        noise.Throttled.Should().BeGreaterThan(0, "the rate-limited tenant must have been held at its limit");
        noise.OverQuota.Should().BeGreaterThan(0, "the other tenant must have been refused for its quota");
        noise.Other.Should().Be(0);
        p95Loaded.Should().BeLessThanOrEqualTo(allowed);
    }

    private static async Task MeasureAsync(PerfGateway gateway, DelayedChatClient provider, int calls, List<double>? samples, CancellationToken ct)
    {
        for (var i = 0; i < calls; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await gateway.ChatAsync(Quiet, "quiet-chat", ct);
            var overheadTicks = Stopwatch.GetTimestamp() - start - provider.LastElapsedTicks;
            samples?.Add(overheadTicks * 1000.0 / Stopwatch.Frequency);
        }
    }

    private static async Task RunNoisyAsync(PerfGateway gateway, string tenant, Noise noise, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!noise.On)
                {
                    await Task.Delay(5, ct);
                    continue;
                }

                await gateway.ChatAsync(tenant, "noisy-chat", ct);
                Interlocked.Increment(ref noise.Succeeded);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ModelThrottledException)
            {
                Interlocked.Increment(ref noise.Throttled);
            }
            catch (QuotaExceededException)
            {
                Interlocked.Increment(ref noise.OverQuota);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref noise.Other);
            }

            try
            {
                await Task.Delay(1, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static double Percentile(List<double> samples, double p)
    {
        var sorted = samples.Order().ToArray();
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    private sealed class Noise
    {
        public volatile bool On;
        public long Succeeded;
        public long Throttled;
        public long OverQuota;
        public long Other;
    }
}
