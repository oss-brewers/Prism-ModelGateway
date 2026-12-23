using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

/// <summary>Helpers shared by the tests of the core.</summary>
internal static class TestSupport
{
    public static readonly ModelRef Chat1 = new("scripted", "chat-1");

    /// <summary>Drives a task that waits on the fake clock, advancing it in steps until the task ends. No test waits in real time.</summary>
    public static async Task<T> Drive<T>(this FakeTimeProvider time, Task<T> task, TimeSpan? step = null, int maxSteps = 2000)
    {
        await Drive(time, (Task)task, step, maxSteps);
        return await task;
    }

    public static async Task Drive(this FakeTimeProvider time, Task task, TimeSpan? step = null, int maxSteps = 2000)
    {
        for (var i = 0; i < maxSteps && !task.IsCompleted; i++)
        {
            await Task.Delay(1);
            if (!task.IsCompleted)
            {
                time.Advance(step ?? TimeSpan.FromMilliseconds(500));
            }
        }

        if (!task.IsCompleted)
        {
            throw new TimeoutException("The task did not end while the fake clock was driven.");
        }
    }

    public static async Task<List<ChatResponseUpdate>> ReadAllAsync(this IAsyncEnumerable<ChatResponseUpdate> stream, CancellationToken ct = default)
    {
        var list = new List<ChatResponseUpdate>();
        await foreach (var update in stream.WithCancellation(ct))
        {
            list.Add(update);
        }

        return list;
    }

    public static async Task<IReadOnlyList<UsageRecord>> RecordsAsync(this GatewayTestHost host)
    {
        await host.FlushAsync();
        await host.Services.GetRequiredService<ChannelUsageRecorder>().DrainSinksAsync(CancellationToken.None);
        return host.Sink.Records;
    }

    /// <summary>A retry random that always returns the same value, so delays are exact.</summary>
    public sealed class FixedRandom(double value) : IRetryRandom
    {
        public double NextDouble() => value;
    }

    /// <summary>Collects the activities of the gateway's source during a test.</summary>
    public sealed class ActivityCollector : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _activities = [];

        public ActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Prism.Gateway",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (_activities) { _activities.Add(a); } },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<Activity> Activities
        {
            get
            {
                lock (_activities)
                {
                    return [.. _activities];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
