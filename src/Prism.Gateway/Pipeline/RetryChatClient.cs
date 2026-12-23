using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Prism.Gateway.Diagnostics;

namespace Prism.Gateway.Pipeline;

/// <summary>The random source of the backoff's jitter; a test fixes it.</summary>
public interface IRetryRandom
{
    /// <summary>A value in [0, 1).</summary>
    /// <returns>The value.</returns>
    double NextDouble();
}

/// <summary>The shared random source.</summary>
public sealed class SharedRetryRandom : IRetryRandom
{
    /// <inheritdoc />
#pragma warning disable CA5394 // Jitter needs no cryptographic randomness.
    public double NextDouble() => Random.Shared.NextDouble();
#pragma warning restore CA5394
}

/// <summary>The one place that retries a model call (GW-RES-1, GW-RES-2, GW-RES-6; design 02, section 5).</summary>
internal sealed class RetryExecutor(ModelRetryPolicy policy, TimeProvider time, IRetryRandom random, GatewayTelemetry telemetry, ILogger logger, bool hasRateLimiter)
{
    public ModelRetryPolicy Policy => policy;

    /// <summary>The delay before attempt n + 1: random between zero and min(MaxDelay, BaseDelay × 2^(n−1)).</summary>
    public TimeSpan ComputeDelay(int attempt)
    {
        var ceiling = Math.Min(policy.MaxDelay.Ticks, policy.BaseDelay.Ticks * Math.Pow(2, attempt - 1));
        return TimeSpan.FromTicks((long)(random.NextDouble() * ceiling));
    }

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        var context = ModelCallContext.Current;
        var start = time.GetUtcNow();
        for (var n = 1; ; n++)
        {
            var end = End(start, context);
            var remaining = end - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                throw Timeout(context);
            }

            if (context is not null)
            {
                context.Attempt = n;
                context.RefusedByRateLimit = false;
            }

            using var attemptCts = new CancellationTokenSource(System.Threading.Timeout.InfiniteTimeSpan, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, attemptCts.Token);
            ArmAttempt(context, attemptCts, Min(policy.AttemptTimeout, remaining));
            Exception failure;
            try
            {
                return await attempt(linked.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (attemptCts.IsCancellationRequested)
            {
                failure = Timeout(context, ex);
            }
            catch (ModelException ex)
            {
                failure = ex;
            }

            telemetry.Errors.Add(1, new KeyValuePair<string, object?>("error.type", ((ModelException)failure).Code));
            if (!await ShouldRetryAsync((ModelException)failure, n, start, context, ct))
            {
                throw failure;
            }
        }
    }

    /// <summary>Decides whether to retry, and waits for the delay. False: throw the failure.</summary>
    public async ValueTask<bool> ShouldRetryAsync(ModelException failure, int attempt, DateTimeOffset start, ModelCallContext? context, CancellationToken ct)
    {
        // Only a provider's rate limit, timeout or unavailability is retried (design 02, section 5.1). A gateway check that failed, a quota or a
        // guard is not: it says Retryable to the consumer, for a later call.
        if (failure is not (ModelThrottledException or ModelTimeoutException or ModelUnavailableException)
            || !failure.Retryable || attempt >= policy.MaxAttempts || context?.RefusedByRateLimit == true)
        {
            return false;
        }

        var delay = failure.RetryAfter ?? ComputeDelay(attempt);
        if (time.GetUtcNow() + delay >= End(start, context))
        {
            return false;
        }

        telemetry.Retries.Add(1, new KeyValuePair<string, object?>("error.type", failure.Code));
        Activity.Current?.AddEvent(new ActivityEvent(GatewayTelemetryNames.RetryEvent, tags: new ActivityTagsCollection
        {
            ["prism.gateway.retry.delay_ms"] = delay.TotalMilliseconds,
            ["error.type"] = failure.Code,
        }));
        Log.Retry(logger, failure.Model?.ToString() ?? context?.Model.Reference.ToString() ?? "unknown", failure.Code, attempt, delay);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, time, ct);
        }

        if (context is not null)
        {
            context.Backoff += delay;
        }

        return true;
    }

    /// <summary>The earlier of the deadline and the end of the total timeout; waits for the rate limit are added to the total.</summary>
    public DateTimeOffset End(DateTimeOffset start, ModelCallContext? context)
    {
        var total = start + policy.TotalTimeout + (context?.RateLimitWait ?? TimeSpan.Zero);
        return context?.Deadline is { } deadline && deadline < total ? deadline : total;
    }

    public void ArmAttempt(ModelCallContext? context, CancellationTokenSource attemptCts, TimeSpan timeout)
    {
        if (context is not null)
        {
            context.PrepareAttempt(attemptCts, timeout);
            if (!hasRateLimiter)
            {
                context.AttemptsSent++;
                context.StartAttemptClock();
            }
        }
        else
        {
            attemptCts.CancelAfter(timeout);
        }
    }

    public ModelTimeoutException Timeout(ModelCallContext? context, Exception? inner = null) =>
        new(context?.Deadline is { } d && time.GetUtcNow() >= d
                ? "The call's deadline passed."
                : "The model did not answer within the attempt's timeout.",
            context?.Model.Reference, inner);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

/// <summary>Decorator 4: retries a transient failure with backoff, within the timeouts and the deadline, and applies the defaults of
/// the connection and the model to the options once for a call (design 02, sections 4 and 5).</summary>
internal sealed class RetryChatClient(IChatClient inner, RetryExecutor retry, ParameterDefaults parameters, TimeProvider time) : DelegatingChatClient(inner)
{
    public ModelRetryPolicy Policy => retry.Policy;

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var merged = parameters.Apply(options);
        return retry.ExecuteAsync(token => base.GetResponseAsync(list, merged, token), cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var merged = parameters.Apply(options);
        var context = ModelCallContext.Current;
        var start = time.GetUtcNow();
        var delivered = false;
        for (var n = 1; ; n++)
        {
            var remaining = retry.End(start, context) - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                throw retry.Timeout(context);
            }

            if (context is not null)
            {
                context.Attempt = n;
                context.RefusedByRateLimit = false;
            }

            using var attemptCts = new CancellationTokenSource(System.Threading.Timeout.InfiniteTimeSpan, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attemptCts.Token);
            retry.ArmAttempt(context, attemptCts, remaining < retry.Policy.AttemptTimeout ? remaining : retry.Policy.AttemptTimeout);
            var enumerator = base.GetStreamingResponseAsync(list, merged, linked.Token).GetAsyncEnumerator(linked.Token);
            ModelException? failure = null;
            try
            {
                while (true)
                {
                    var step = await StreamStep.MoveNextAsync(enumerator);
                    if (step.Error is not null)
                    {
                        failure = Classify(step.Error, attemptCts, context, cancellationToken);
                        break;
                    }

                    if (!step.HasValue)
                    {
                        yield break;
                    }

                    delivered = true;
                    var update = enumerator.Current;
                    yield return update;
                    if (context?.Deadline is { } deadline)
                    {
                        var left = deadline - time.GetUtcNow();
                        context.RestartAttemptClock(left < retry.Policy.AttemptTimeout ? (left > TimeSpan.Zero ? left : TimeSpan.Zero) : retry.Policy.AttemptTimeout);
                    }
                    else
                    {
                        context?.RestartAttemptClock(retry.Policy.AttemptTimeout);
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            if (delivered || !await retry.ShouldRetryAsync(failure!, n, start, context, cancellationToken))
            {
                throw failure;
            }
        }
    }

    private ModelException Classify(Exception error, CancellationTokenSource attemptCts, ModelCallContext? context, CancellationToken callerToken)
    {
        switch (error)
        {
            case OperationCanceledException when callerToken.IsCancellationRequested:
                StreamStep.Rethrow(error);
                return null!;
            case OperationCanceledException when attemptCts.IsCancellationRequested:
                return retry.Timeout(context, error);
            case ModelException model:
                return model;
            default:
                StreamStep.Rethrow(error);
                return null!;
        }
    }
}

/// <summary>Moves an enumerator and captures its exception, so that an iterator can decide without a catch around its yield.</summary>
internal static class StreamStep
{
    public static async ValueTask<(bool HasValue, Exception? Error)> MoveNextAsync<T>(IAsyncEnumerator<T> enumerator)
    {
        try
        {
            return (await enumerator.MoveNextAsync(), null);
        }
        catch (Exception ex)
        {
            return (false, ex);
        }
    }

    public static void Rethrow(Exception error) => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
}
