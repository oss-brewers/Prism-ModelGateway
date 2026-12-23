using CsCheck;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Pipeline;
using Prism.Gateway.RateLimiting;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

internal static class Resilience
{
    public static GatewayTestHost.Builder Host(params ScriptedResponse[] script) => GatewayTestHost.Create()
        .WithModel("chat-1", script)
        .WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0)));

    public static ModelException Unavailable() => new ModelUnavailableException("503", TestSupport.Chat1);
}

[Trait("Category", "Unit")]
public sealed class RetryChatClientTests
{
    public static TheoryData<string, bool> Errors => new()
    {
        { "throttled", true }, { "timeout", true }, { "unavailable", true },
        { "auth", false }, { "bad_request", false }, { "bad_response", false }, { "capability", false },
    };

    private static ModelException Make(string kind) => kind switch
    {
        "throttled" => new ModelThrottledException("429", TestSupport.Chat1),
        "timeout" => new ModelTimeoutException("504", TestSupport.Chat1),
        "unavailable" => new ModelUnavailableException("503", TestSupport.Chat1),
        "auth" => new ModelAuthenticationException("401", TestSupport.Chat1),
        "bad_request" => new ModelRequestException("400", TestSupport.Chat1),
        "bad_response" => new ModelResponseException("garbage", TestSupport.Chat1),
        _ => new ModelCapabilityException(TestSupport.Chat1, ModelCapabilities.Tools),
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task Each_retryable_error_is_retried_and_each_other_is_not(string kind, bool retried)
    {
        await using var host = await Resilience.Host(ScriptedResponse.Failing(Make(kind)), ScriptedResponse.WithText("ok")).BuildAsync();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        if (retried)
        {
            (await host.Time.Drive(call)).Text.Should().Be("ok");
            host.Provider.ChatClient("chat-1").Calls.Should().Be(2);
        }
        else
        {
            await host.Time.Invoking(t => t.Drive(call)).Should().ThrowAsync<ModelException>();
            host.Provider.ChatClient("chat-1").Calls.Should().Be(1);
        }
    }

    [Fact]
    public void Delays_grow_exponentially_within_the_jitter_bounds()
    {
        var policy = new ModelRetryPolicy();
        Gen.Select(Gen.Double[0.0, 0.999999], Gen.Int[1, 9]).Sample((r, attempt) =>
        {
            var retry = new RetryExecutor(policy, TimeProvider.System, new TestSupport.FixedRandom(r), new GatewayTelemetry(Options.Create(new PrismGatewayOptions())), NullLogger.Instance, false);
            var ceiling = Math.Min(policy.MaxDelay.Ticks, policy.BaseDelay.Ticks * Math.Pow(2, attempt - 1));
            var delay = retry.ComputeDelay(attempt);
            return delay >= TimeSpan.Zero && delay.Ticks <= ceiling;
        });
    }

    [Fact]
    public async Task RetryAfter_is_honoured_even_past_the_maximum_delay()
    {
        await using var host = await Resilience.Host(ScriptedResponse.Failing(new ModelThrottledException("429", TestSupport.Chat1, TimeSpan.FromSeconds(40))),
            ScriptedResponse.WithText("ok")).BuildAsync();
        var start = host.Time.GetUtcNow();
        await host.Time.Drive((await host.ChatAsync("chat-1")).GetResponseAsync("x"));
        (host.Time.GetUtcNow() - start).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task Attempts_stop_at_the_maximum()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Failure = Resilience.Unavailable(), Repeat = true, Usage = null }).BuildAsync();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.Time.Invoking(t => t.Drive(call)).Should().ThrowAsync<ModelUnavailableException>();
        host.Provider.ChatClient("chat-1").Calls.Should().Be(4);
    }

    [Fact]
    public async Task A_stream_is_retried_before_its_first_update_and_never_after()
    {
        await using (var host = await Resilience.Host(new ScriptedResponse { Text = "abc", StreamFailure = Resilience.Unavailable(), FailAfterUpdates = 0 }, ScriptedResponse.WithText("ok")).BuildAsync())
        {
            (await host.Time.Drive((await host.ChatAsync("chat-1")).GetStreamingResponseAsync("x").ReadAllAsync())).ToChatResponse().Text.Should().Be("ok");
            host.Provider.ChatClient("chat-1").Calls.Should().Be(2);
        }

        await using (var host = await Resilience.Host(new ScriptedResponse { Text = "abcdefgh", ChunkSize = 2, StreamFailure = Resilience.Unavailable(), FailAfterUpdates = 2 }, ScriptedResponse.WithText("ok")).BuildAsync())
        {
            var call = (await host.ChatAsync("chat-1")).GetStreamingResponseAsync("x").ReadAllAsync();
            await host.Time.Invoking(t => t.Drive(call)).Should().ThrowAsync<ModelUnavailableException>();
            host.Provider.ChatClient("chat-1").Calls.Should().Be(1);
        }
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_retried()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Text = "late", Delay = TimeSpan.FromSeconds(30) }, ScriptedResponse.WithText("never")).BuildAsync();
        using var cts = new CancellationTokenSource();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x", cancellationToken: cts.Token);
        await cts.CancelAsync();
        await call.Invoking(c => c).Should().ThrowAsync<OperationCanceledException>();
        host.Provider.ChatClient("chat-1").Calls.Should().Be(1);
    }
}

[Trait("Category", "Unit")]
public sealed class TimeoutTests
{
    [Fact]
    public async Task An_attempt_past_its_timeout_is_cancelled_and_reported_as_model_timeout()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Text = "slow", Delay = TimeSpan.FromSeconds(300) })
            .WithSetting("Retry:MaxAttempts", "1").BuildAsync();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        var start = host.Time.GetUtcNow();
        (await host.Time.Invoking(t => t.Drive(call, TimeSpan.FromSeconds(5))).Should().ThrowAsync<ModelTimeoutException>()).Which.Code.Should().Be("model.timeout");
        (host.Time.GetUtcNow() - start).Should().BeCloseTo(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task The_total_timeout_ends_the_retries_and_both_apply_by_default()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Text = "slow", Delay = TimeSpan.FromSeconds(300), Repeat = true }).BuildAsync();
        var start = host.Time.GetUtcNow();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await host.Time.Invoking(t => t.Drive(call, TimeSpan.FromSeconds(5))).Should().ThrowAsync<ModelTimeoutException>();
        (host.Time.GetUtcNow() - start).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(186));
        host.Provider.ChatClient("chat-1").Calls.Should().Be(2, "the second attempt gets only what remains of the 180 s total");
    }

    [Fact]
    public async Task A_connections_own_policy_overrides_the_deployments()
    {
        await using var host = await Resilience.Host(ScriptedResponse.Failing(Resilience.Unavailable()), ScriptedResponse.WithText("ok"))
            .WithSetting("Connections:scripted:Retry:MaxAttempts", "1").BuildAsync();
        await host.Time.Invoking(async t => await t.Drive((await host.ChatAsync("chat-1")).GetResponseAsync("x"))).Should().ThrowAsync<ModelUnavailableException>();
    }
}

[Trait("Category", "Component")]
public sealed class RetryLevelTests
{
    [Fact]
    public async Task With_a_provider_that_fails_once_the_provider_is_called_twice_and_the_consumers_decorator_sees_one_call()
    {
        await using var host = await Resilience.Host(ScriptedResponse.Failing(Resilience.Unavailable()), ScriptedResponse.WithText("ok")).BuildAsync();
        var seen = 0;
        var chat = (await host.ChatAsync("chat-1")).AsBuilder().Use((messages, options, next, ct) => { Interlocked.Increment(ref seen); return next(messages, options, ct); }).Build();
        await host.Time.Drive(chat.GetResponseAsync("x"));
        seen.Should().Be(1);
        host.Provider.ChatClient("chat-1").Calls.Should().Be(2);
        (await host.RecordsAsync()).Single().Attempts.Should().Be(2);
    }

    [Fact]
    public async Task An_exhausted_retry_surfaces_one_exception_with_Retryable_as_the_last_error_had_it()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Failure = new ModelThrottledException("429", TestSupport.Chat1), Repeat = true, Usage = null }).BuildAsync();
        var call = (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        (await host.Time.Invoking(t => t.Drive(call)).Should().ThrowAsync<ModelThrottledException>()).Which.Retryable.Should().BeTrue();
    }
}

[Trait("Category", "Component")]
public sealed class FallbackChatClientTests
{
    private static GatewayTestHost.Builder Route(ScriptedResponse first, ScriptedResponse second, ScriptedResponse? third = null) => GatewayTestHost.Create()
        .WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0)))
        .WithSetting("Retry:MaxAttempts", "1")
        .WithModels(p =>
        {
            p.AddChatModel("a", new ScriptedChatClient(first));
            p.AddChatModel("b", new ScriptedChatClient(second));
            p.AddChatModel("c", new ScriptedChatClient(third ?? ScriptedResponse.WithText("c")));
        })
        .WithSetting("Routes:main:0", "scripted/a").WithSetting("Routes:main:1", "scripted/b");

    private static async Task<IChatClient> Client(GatewayTestHost host, params string[] fallbacks) =>
        await host.Gateway.GetChatClientAsync(host.Request("x") with { Target = new ModelTarget.Route("main"), Fallbacks = fallbacks.Select(f => new ModelRef("scripted", f)).ToList() }, default);

    public static TheoryData<string, bool> Table => new()
    {
        { "throttled", true }, { "timeout", true }, { "unavailable", true }, { "auth", false }, { "bad_request", false }, { "bad_response", false },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public async Task Each_row_of_the_fallback_table(string kind, bool fallsBack)
    {
        ModelException failure = kind switch
        {
            "throttled" => new ModelThrottledException("429", new ModelRef("scripted", "a")),
            "timeout" => new ModelTimeoutException("504", new ModelRef("scripted", "a")),
            "unavailable" => new ModelUnavailableException("503", new ModelRef("scripted", "a")),
            "auth" => new ModelAuthenticationException("401", new ModelRef("scripted", "a")),
            "bad_request" => new ModelRequestException("400", new ModelRef("scripted", "a")),
            _ => new ModelResponseException("?", new ModelRef("scripted", "a")),
        };
        await using var host = await Route(ScriptedResponse.Failing(failure), ScriptedResponse.WithText("b")).BuildAsync();
        var call = (await Client(host)).GetResponseAsync("x");
        if (fallsBack)
        {
            var response = await call;
            response.Text.Should().Be("b");
            response.GetGatewayUsage()!.FailedOver.Should().Equal(new ModelRef("scripted", "a"));
            var records = await host.RecordsAsync();
            records.Select(r => (r.Model, r.Outcome)).Should().BeEquivalentTo([("a", UsageOutcome.FailedOver), ("b", UsageOutcome.Succeeded)]);
        }
        else
        {
            await call.Invoking(c => c).Should().ThrowAsync<ModelException>();
            host.Provider.ChatClient("b").Calls.Should().Be(0);
        }
    }

    [Fact]
    public async Task The_order_is_the_routes_then_the_requests()
    {
        await using var host = await Route(ScriptedResponse.Failing(Resilience.Unavailable()), ScriptedResponse.Failing(Resilience.Unavailable())).BuildAsync();
        var response = await (await Client(host, "c")).GetResponseAsync("x");
        response.Text.Should().Be("c");
        response.GetGatewayUsage()!.FailedOver.Select(m => m.Model).Should().Equal("a", "b");
    }

    [Fact]
    public async Task No_fallback_after_the_first_streamed_update()
    {
        await using var host = await Route(new ScriptedResponse { Text = "abcdef", ChunkSize = 2, StreamFailure = Resilience.Unavailable(), FailAfterUpdates = 1 }, ScriptedResponse.WithText("b")).BuildAsync();
        await (await Client(host)).Invoking(c => c.GetStreamingResponseAsync("x").ReadAllAsync()).Should().ThrowAsync<ModelUnavailableException>();
        host.Provider.ChatClient("b").Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_stream_falls_back_before_its_first_update()
    {
        await using var host = await Route(new ScriptedResponse { Text = "abc", StreamFailure = Resilience.Unavailable(), FailAfterUpdates = 0 }, ScriptedResponse.WithText("bee")).BuildAsync();
        var updates = await (await Client(host)).GetStreamingResponseAsync("x").ReadAllAsync();
        updates.ToChatResponse().Text.Should().Be("bee");
        updates[^1].GetGatewayUsage()!.FailedOver.Should().ContainSingle();
    }

    [Fact]
    public async Task When_every_model_fails_the_last_error_surfaces()
    {
        await using var host = await Route(ScriptedResponse.Failing(Resilience.Unavailable()), ScriptedResponse.Failing(new ModelTimeoutException("504", new ModelRef("scripted", "b")))).BuildAsync();
        (await (await Client(host)).Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelTimeoutException>()).Which.Model!.Value.Model.Should().Be("b");
        (await host.RecordsAsync()).Select(r => r.Outcome).Should().BeEquivalentTo([UsageOutcome.FailedOver, UsageOutcome.Failed]);
    }
}

[Trait("Category", "Component")]
public sealed class DeadlineTests
{
    [Fact]
    public async Task A_deadline_in_the_past_fails_at_once_with_no_provider_call()
    {
        await using var host = await Resilience.Host(ScriptedResponse.WithText("never")).BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Deadline = host.Time.GetUtcNow().AddSeconds(-1) }, default);
        await chat.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelTimeoutException>();
        host.Provider.ChatClient("chat-1").Calls.Should().Be(0);
        (await host.RecordsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_retry_that_would_end_after_the_deadline_is_not_started()
    {
        await using var host = await Resilience.Host(ScriptedResponse.Failing(new ModelThrottledException("429", TestSupport.Chat1, TimeSpan.FromSeconds(10))), ScriptedResponse.WithText("ok")).BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Deadline = host.Time.GetUtcNow().AddSeconds(5) }, default);
        (await chat.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelThrottledException>()).Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(10));
        host.Provider.ChatClient("chat-1").Calls.Should().Be(1);
    }

    [Fact]
    public async Task The_deadline_passing_during_an_attempt_is_model_timeout_and_no_fallback_is_started_after_it()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p =>
            {
                p.AddChatModel("a", new ScriptedChatClient(new ScriptedResponse { Text = "slow", Delay = TimeSpan.FromSeconds(60) }));
                p.AddChatModel("b", new ScriptedChatClient(ScriptedResponse.WithText("b")));
            }).BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(host.Request("a") with { Fallbacks = [new ModelRef("scripted", "b")], Deadline = host.Time.GetUtcNow().AddSeconds(10) }, default);
        var call = chat.GetResponseAsync("x");
        await host.Time.Invoking(t => t.Drive(call)).Should().ThrowAsync<ModelTimeoutException>();
        host.Provider.ChatClient("b").Calls.Should().Be(0);
        (await host.RecordsAsync()).Single().ErrorCode.Should().Be("model.timeout", "a deadline is recorded as a failure, never as a cancellation");
    }

    [Fact]
    public async Task A_wait_for_a_rate_limit_is_cut_at_the_deadline()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Text = "ok", Repeat = true })
            .WithSetting("RateLimits:Connections:scripted:RequestsPerMinute", "1").BuildAsync();
        var background = host.Request("chat-1") with { Use = new ModelUse("bulk") { Lane = ModelLane.Background } };
        await (await host.Gateway.GetChatClientAsync(background, default)).GetResponseAsync("first");
        var chat = await host.Gateway.GetChatClientAsync(background with { Deadline = host.Time.GetUtcNow().AddSeconds(10) }, default);
        (await chat.Invoking(c => c.GetResponseAsync("second")).Should().ThrowAsync<ModelThrottledException>()).Which.RetryAfter.Should().BeGreaterThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task With_no_deadline_the_timeouts_alone_apply()
    {
        await using var host = await Resilience.Host(new ScriptedResponse { Text = "slow", Delay = TimeSpan.FromSeconds(100) }).BuildAsync();
        (await host.Time.Drive((await host.ChatAsync("chat-1")).GetResponseAsync("x"), TimeSpan.FromSeconds(1))).Text.Should().Be("slow",
            "a 100 s answer fits the 120 s attempt timeout");
    }
}

[Trait("Category", "Component")]
public sealed class RateLimitingChatClientTests
{
    private static GatewayTestHost.Builder Limited(string rpm = "2", string? tpm = null)
    {
        var builder = Resilience.Host(new ScriptedResponse { Text = "ok", Repeat = true }).WithSetting("RateLimits:Connections:scripted:RequestsPerMinute", rpm);
        return tpm is null ? builder : builder.WithSetting("RateLimits:Connections:scripted:TokensPerMinute", tpm);
    }

    [Fact]
    public async Task A_call_within_the_limit_passes_with_no_wait()
    {
        await using var host = await Limited().BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        await chat.GetResponseAsync("1");
        await chat.GetResponseAsync("2");
        host.Provider.ChatClient("chat-1").Calls.Should().Be(2);
    }

    [Fact]
    public async Task An_interactive_call_that_would_wait_too_long_is_refused_with_a_retry_time()
    {
        await using var host = await Limited().BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        await chat.GetResponseAsync("1");
        await chat.GetResponseAsync("2");
        var refusal = (await chat.Invoking(c => c.GetResponseAsync("3")).Should().ThrowAsync<ModelThrottledException>()).Which;
        refusal.RetryAfter.Should().BeGreaterThan(TimeSpan.FromSeconds(2));
        host.Provider.ChatClient("chat-1").Calls.Should().Be(2, "a refusal is not retried and reaches no provider");
        (await host.RecordsAsync()).Should().HaveCount(2, "a call the limiter refused before any attempt makes no record");
    }

    [Fact]
    public async Task A_background_call_waits_and_then_runs()
    {
        await using var host = await Limited("1").BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Use = new ModelUse("bulk") { Lane = ModelLane.Background } }, default);
        await chat.GetResponseAsync("1");
        var second = chat.GetResponseAsync("2");
        await Task.Delay(20);
        second.IsCompleted.Should().BeFalse();
        (await host.Time.Drive(second, TimeSpan.FromSeconds(5))).Text.Should().Be("ok");
    }

    [Fact]
    public async Task The_estimate_is_replaced_by_the_reported_usage()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true, Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 50 } })
            .WithSetting("RateLimits:Connections:scripted:TokensPerMinute", "10000").BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("hello");
        var buckets = host.Services.GetRequiredService<RateLimiterRegistry>().Get("tenant-a", "scripted", null, 10000);
        buckets.Tokens!.Balance.Should().BeApproximately(10000 - 150, 1, "the 1024-token estimate was replaced by the 150 reported");
    }

    [Fact]
    public void A_bucket_never_goes_below_what_the_arithmetic_allows()
    {
        Gen.Select(Gen.Int[1, 1000], Gen.Int[0, 50].Array[1, 20]).Sample((limit, takes) =>
        {
            var time = new FakeTimeProvider();
            var bucket = new TokenBucket(limit, time);
            double taken = 0;
            foreach (var take in takes)
            {
                if (bucket.WaitFor(take) == TimeSpan.Zero)
                {
                    bucket.Take(take);
                    taken += take;
                }
            }

            return bucket.Balance >= limit - taken - 1e-6 && bucket.Balance <= limit && bucket.Balance >= -50;
        });
    }

    [Fact]
    public async Task Two_tenants_have_separate_buckets()
    {
        await using var host = await Limited("1").BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("a");
        var other = await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Tenant = "tenant-b" }, default);
        (await other.GetResponseAsync("b")).Text.Should().Be("ok", "a tenant at its limit delays or refuses its own calls only");
    }

    [Fact]
    public async Task A_tenants_settings_can_lower_a_limit()
    {
        await using var host = await Limited("100")
            .WithTenantSettings("tenant-a", new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["scripted"] = new(1, null) } }).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        await chat.GetResponseAsync("a");
        await chat.Invoking(c => c.GetResponseAsync("b")).Should().ThrowAsync<ModelThrottledException>();
    }
}
