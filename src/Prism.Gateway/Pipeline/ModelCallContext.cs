using Microsoft.Extensions.AI;

namespace Prism.Gateway.Pipeline;

/// <summary>The context of one call on one model (design 02, section 2). Ambient for the length of a call, because the
/// telemetry decorator of <c>Microsoft.Extensions.AI</c> stands between the gateway's decorators and cannot pass a value on.</summary>
internal sealed class ModelCallContext
{
    private static readonly AsyncLocal<ModelCallContext?> CurrentValue = new();
    private CancellationTokenSource? _attemptCts;
    private TimeSpan _attemptTimeout;
    private bool _clockStarted;

    public static ModelCallContext? Current
    {
        get => CurrentValue.Value;
        set => CurrentValue.Value = value;
    }

    public required string Tenant { get; init; }
    public required ModelUse Use { get; init; }
    public required ModelDescriptor Model { get; init; }
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>The attempt in flight, from 1.</summary>
    public int Attempt { get; set; }

    /// <summary>Attempts that were admitted and sent to the provider.</summary>
    public int AttemptsSent { get; set; }

    /// <summary>What the attempts waited for the gateway's own limit.</summary>
    public TimeSpan RateLimitWait { get; set; }

    /// <summary>Backoff delays taken by the retry decorator.</summary>
    public TimeSpan Backoff { get; set; }

    /// <summary>Time spent beneath the model metadata decorator, rate-limit waits included.</summary>
    public TimeSpan InnerTime { get; set; }

    /// <summary>Set by the limiter before it refuses: such a failure is not retried.</summary>
    public bool RefusedByRateLimit { get; set; }

    /// <summary>Usage reported by embedding batches that completed, so that a failed call still records it.</summary>
    public UsageDetails PartialUsage { get; } = new();

    /// <summary>Vectors of embedding batches that succeeded, kept across a retry.</summary>
    public Dictionary<int, GeneratedEmbeddings<Embedding<float>>> CompletedBatches { get; } = [];

    /// <summary>Arms the attempt in flight: its timeout starts now.</summary>
    public void StartAttemptClock()
    {
        if (!_clockStarted && _attemptCts is not null)
        {
            _clockStarted = true;
            _attemptCts.CancelAfter(_attemptTimeout);
        }
    }

    /// <summary>Prepares the clock of a new attempt; the limiter or the retry decorator starts it.</summary>
    public void PrepareAttempt(CancellationTokenSource attemptCts, TimeSpan timeout)
    {
        _attemptCts = attemptCts;
        _attemptTimeout = timeout;
        _clockStarted = false;
    }

    /// <summary>Re-arms the clock for the wait for the next update of a stream.</summary>
    public void RestartAttemptClock(TimeSpan timeout)
    {
        if (_attemptCts is not null && _clockStarted)
        {
            _attemptCts.CancelAfter(timeout);
        }
    }
}

/// <summary>What a fallback decorator tells the metering decorator of a model beneath it, for the call in flight.</summary>
internal sealed class FallbackCallState
{
    private static readonly AsyncLocal<FallbackCallState?> CurrentValue = new();

    public static FallbackCallState? Current
    {
        get => CurrentValue.Value;
        set => CurrentValue.Value = value;
    }

    /// <summary>Whether another model would be tried after this one fails.</summary>
    public bool HasNext { get; init; }
}

/// <summary>When a failure may pass to the next model of a route (design 02, section 6).</summary>
internal static class FallbackRules
{
    public static bool IsPassable(Exception exception) =>
        exception is ModelThrottledException or ModelTimeoutException or ModelUnavailableException;
}
