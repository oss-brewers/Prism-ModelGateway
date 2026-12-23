using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Quotas;
using Prism.Gateway.RateLimiting;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

// Exact cases for the code under the mutation gate (build/mutation-scope.json): the arithmetic of the token bucket, the quota combination,
// the retry executor's delays and end, and every branch of the narrowing rule. The property tests elsewhere check bounds; these pin values.

[Trait("Category", "Unit")]
public sealed class TokenBucketArithmeticTests
{
    [Fact]
    public void A_bucket_refills_at_a_sixtieth_of_its_limit_each_second_up_to_its_capacity()
    {
        var time = new FakeTimeProvider();
        var bucket = new TokenBucket(60, time);
        bucket.Take(60);
        time.Advance(TimeSpan.FromSeconds(10));
        bucket.Balance.Should().BeApproximately(10, 1e-9);
        time.Advance(TimeSpan.FromMinutes(10));
        bucket.Balance.Should().Be(60, "the balance never rises above the limit of one minute");
    }

    [Fact]
    public void The_wait_is_the_time_the_shortfall_takes_to_refill()
    {
        var time = new FakeTimeProvider();
        var bucket = new TokenBucket(60, time);
        bucket.Take(60);
        bucket.WaitFor(30).Should().Be(TimeSpan.FromSeconds(30));
        bucket.Take(-15);
        bucket.WaitFor(30).Should().Be(TimeSpan.FromSeconds(15));
        bucket.WaitFor(15).Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Take_and_adjust_refill_first_so_time_that_passed_is_not_lost_above_the_capacity()
    {
        var time = new FakeTimeProvider();
        var taken = new TokenBucket(60, time);
        taken.Take(60);
        time.Advance(TimeSpan.FromMinutes(2));
        taken.Take(10);
        taken.Balance.Should().BeApproximately(50, 1e-9);

        var adjusted = new TokenBucket(60, time);
        adjusted.Take(60);
        time.Advance(TimeSpan.FromMinutes(2));
        adjusted.Adjust(-10);
        adjusted.Balance.Should().BeApproximately(50, 1e-9);
    }

    [Fact]
    public void A_lower_limit_lowers_the_capacity_and_clamps_the_balance()
    {
        var time = new FakeTimeProvider();
        var bucket = new TokenBucket(100, time);
        bucket.Take(20);
        bucket.SetLimit(50);
        bucket.Capacity.Should().Be(50);
        bucket.Balance.Should().BeApproximately(50, 1e-9);
    }

    [Fact]
    public void A_new_limit_settles_the_refill_owed_at_the_old_rate_first()
    {
        var time = new FakeTimeProvider();
        var bucket = new TokenBucket(100, time);
        bucket.Take(100);
        time.Advance(TimeSpan.FromSeconds(30));
        bucket.SetLimit(200);
        bucket.Balance.Should().BeApproximately(50, 1e-9, "thirty seconds at 100 a minute, not at 200");
    }

    [Fact]
    public void The_registry_moves_an_existing_bucket_to_a_changed_limit_and_keeps_it_for_an_unchanged_one()
    {
        var registry = new RateLimiterRegistry(new FakeTimeProvider());
        var first = registry.Get("t", "c", 10, null);
        var bucket = first.Requests!;
        bucket.Take(4);
        registry.Get("t", "c", 10, null).Requests.Should().BeSameAs(bucket);
        bucket.Balance.Should().BeApproximately(6, 1e-9);
        registry.Get("t", "c", 5, null).Requests.Should().BeSameAs(bucket);
        bucket.Capacity.Should().Be(5);
        bucket.Balance.Should().BeApproximately(5, 1e-9);
        registry.Get("t", "c", null, null).Requests.Should().BeNull("a limit that is removed removes its bucket");
    }

    [Fact]
    public void Removing_a_tenant_removes_its_buckets_only()
    {
        var registry = new RateLimiterRegistry(new FakeTimeProvider());
        var a = registry.Get("a", "c", 10, null);
        var b = registry.Get("b", "c", 10, null);
        registry.Get("a", "d", 10, null);
        registry.RemoveTenant("a");
        registry.Count.Should().Be(1);
        registry.Get("b", "c", 10, null).Should().BeSameAs(b);
        registry.Get("a", "c", 10, null).Should().NotBeSameAs(a);
    }
}

[Trait("Category", "Unit")]
public sealed class EffectiveQuotaTests
{
    [Fact]
    public void An_assignment_wins_over_the_default_kind_by_kind()
    {
        var combined = EffectiveQuotas.Combine(new TenantQuotas { TokensPerDay = 100 }, new TenantQuotas { TokensPerDay = 200, CostPerDay = 7 }, null);
        combined.TokensPerDay.Should().Be(100);
        combined.CostPerDay.Should().Be(7, "a kind the assignment leaves out takes the default");
        combined.TokensPerMonth.Should().BeNull();
    }

    [Fact]
    public void A_tenants_cap_can_only_lower_the_limit_in_force()
    {
        var defaults = new TenantQuotas { TokensPerDay = 100, CostPerMonth = 50m };
        EffectiveQuotas.Combine(null, defaults, new TenantQuotas { TokensPerDay = 40 }).TokensPerDay.Should().Be(40);
        EffectiveQuotas.Combine(null, defaults, new TenantQuotas { TokensPerDay = 400 }).TokensPerDay.Should().Be(100);
        EffectiveQuotas.Combine(null, defaults, new TenantQuotas { CostPerDay = 3.5m }).CostPerDay.Should().Be(3.5m, "a cap with no limit in force is the limit");
        EffectiveQuotas.Combine(null, defaults, new TenantQuotas { CostPerDay = 3.5m }).CostPerMonth.Should().Be(50m);
        EffectiveQuotas.InForce(new TenantQuotas { CostPerMonth = 20m }, defaults).CostPerMonth.Should().Be(20m);
    }
}

[Trait("Category", "Unit")]
public sealed class RetryExecutorArithmeticTests
{
    private static RetryExecutor Executor(TimeProvider time, double random = 0.5, ModelRetryPolicy? policy = null) =>
        new(policy ?? new ModelRetryPolicy(), time, new TestSupport.FixedRandom(random), new GatewayTelemetry(Options.Create(new PrismGatewayOptions())), NullLogger.Instance, false);

    private static ModelCallContext Context(DateTimeOffset? deadline = null) => new()
    {
        Tenant = "t", Use = new ModelUse("f"), Model = new ModelDescriptor(TestSupport.Chat1, ModelKind.Chat, ModelCapabilities.None), Deadline = deadline,
    };

    [Fact]
    public void The_delay_is_the_random_share_of_the_doubling_ceiling_capped_at_the_maximum()
    {
        var retry = Executor(TimeProvider.System);
        retry.ComputeDelay(1).Should().Be(TimeSpan.FromSeconds(0.5));
        retry.ComputeDelay(3).Should().Be(TimeSpan.FromSeconds(2));
        retry.ComputeDelay(10).Should().Be(TimeSpan.FromSeconds(15), "the ceiling is MaxDelay, 30 s");
    }

    [Fact]
    public void The_end_is_the_total_timeout_plus_rate_limit_waits_or_the_deadline_if_earlier()
    {
        var start = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var retry = Executor(TimeProvider.System);
        retry.End(start, null).Should().Be(start.AddSeconds(180));
        var waited = Context();
        waited.RateLimitWait = TimeSpan.FromSeconds(20);
        retry.End(start, waited).Should().Be(start.AddSeconds(200));
        retry.End(start, Context(start.AddSeconds(100))).Should().Be(start.AddSeconds(100));
        retry.End(start, Context(start.AddSeconds(300))).Should().Be(start.AddSeconds(180));
    }

    [Fact]
    public void A_timeout_names_the_deadline_once_it_is_reached_and_the_attempt_before()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var retry = Executor(time);
        retry.Timeout(Context(time.GetUtcNow())).Message.Should().Be("The call's deadline passed.");
        retry.Timeout(Context(time.GetUtcNow().AddSeconds(1))).Message.Should().Be("The model did not answer within the attempt's timeout.");
        retry.Timeout(null).Message.Should().Be("The model did not answer within the attempt's timeout.");
    }

    [Fact]
    public async Task A_retry_whose_delay_reaches_the_end_is_not_made()
    {
        var time = new FakeTimeProvider();
        var retry = Executor(time, policy: new ModelRetryPolicy { TotalTimeout = TimeSpan.FromSeconds(10) });
        var failure = new ModelThrottledException("429", TestSupport.Chat1, TimeSpan.FromSeconds(10));
        (await retry.ShouldRetryAsync(failure, 1, time.GetUtcNow(), Context(), default)).Should().BeFalse();
    }

    [Fact]
    public async Task A_retry_adds_its_delay_to_the_calls_backoff()
    {
        var time = new FakeTimeProvider();
        var retry = Executor(time, policy: new ModelRetryPolicy { TotalTimeout = TimeSpan.FromSeconds(10) });
        var context = Context();
        var decision = retry.ShouldRetryAsync(new ModelThrottledException("429", TestSupport.Chat1, TimeSpan.FromSeconds(2)), 1, time.GetUtcNow(), context, default);
        time.Advance(TimeSpan.FromSeconds(2));
        (await decision).Should().BeTrue();
        context.Backoff.Should().Be(TimeSpan.FromSeconds(2));
    }
}

[Trait("Category", "Component")]
public sealed class RateLimitedAttemptTests
{
    [Fact]
    public async Task With_a_rate_limiter_each_attempt_sent_is_counted_once_in_the_usage_record()
    {
        await using var host = await Resilience.Host(ScriptedResponse.Failing(Resilience.Unavailable()), ScriptedResponse.WithText("ok"))
            .WithSetting("RateLimits:Connections:scripted:RequestsPerMinute", "100").BuildAsync();
        await host.Time.Drive((await host.ChatAsync("chat-1")).GetResponseAsync("x"));
        (await host.RecordsAsync()).Single().Attempts.Should().Be(2);
    }
}

[Trait("Category", "Unit")]
public sealed class NarrowingRuleBranchTests
{
    private static readonly DeploymentLimits Limits = new(true, false,
        new Dictionary<string, ConnectionRateLimitOptions> { ["c"] = new() { RequestsPerMinute = 100, TokensPerMinute = 1000 } }, 13, 35);

    private static readonly DeploymentLimits Closed = Limits with { AllowTenantConnections = false };

    private static Dictionary<string, TenantConnection> Own(bool insecure = false) => new() { ["mine"] = new() { Provider = "p", AllowInsecureTransport = insecure } };

    [Fact]
    public void A_tenant_connection_is_refused_where_the_deployment_allows_none()
    {
        SettingsNarrowing.FindWidening(new TenantModelSettings { Connections = Own() }, Closed, TenantQuotas.None).Should().Equal("Connections");
        SettingsNarrowing.FindWidening(new TenantModelSettings { Connections = Own() }, Limits, TenantQuotas.None).Should().BeEmpty();
        SettingsNarrowing.FindWidening(new TenantModelSettings { Connections = Own(insecure: true) }, Limits with { AllowTenantInsecureTransport = true }, TenantQuotas.None)
            .Should().BeEmpty();
    }

    [Fact]
    public void Rate_limits_on_a_tenants_own_connection_or_one_the_deployment_does_not_limit_widen_nothing()
    {
        var own = new TenantModelSettings { Connections = Own(), RateLimits = new Dictionary<string, ConnectionRateLimit> { ["mine"] = new(9999, 99999) } };
        SettingsNarrowing.FindWidening(own, Limits, TenantQuotas.None).Should().BeEmpty();
        var unlimited = new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["other"] = new(9999, 99999) } };
        SettingsNarrowing.FindWidening(unlimited, Limits, TenantQuotas.None).Should().BeEmpty();
    }

    [Fact]
    public void Tokens_per_minute_above_the_deployments_is_refused_and_at_it_accepted()
    {
        SettingsNarrowing.FindWidening(new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["c"] = new(null, 1001) } }, Limits, TenantQuotas.None)
            .Should().Equal("RateLimits:c:TokensPerMinute");
        SettingsNarrowing.FindWidening(new TenantModelSettings { RateLimits = new Dictionary<string, ConnectionRateLimit> { ["c"] = new(100, 1000) } }, Limits, TenantQuotas.None)
            .Should().BeEmpty();
    }

    [Fact]
    public void Retention_is_accepted_at_both_bounds_and_refused_beyond_either()
    {
        foreach (var (days, widened) in new[] { (34, true), (35, false), (403, false), (404, true) })
        {
            SettingsNarrowing.FindWidening(new TenantModelSettings { RetentionDays = days }, Limits, TenantQuotas.None)
                .Should().Equal(widened ? ["RetentionDays"] : Array.Empty<string>(), $"{days} days");
            var (narrowed, clamped) = SettingsNarrowing.Narrow(new TenantModelSettings { RetentionDays = days }, Limits);
            narrowed.RetentionDays.Should().Be(Math.Clamp(days, 35, 403));
            clamped.Contains("RetentionDays").Should().Be(widened, $"{days} days");
        }
    }

    [Fact]
    public void A_quota_cap_of_a_kind_with_no_limit_in_force_widens_nothing() =>
        SettingsNarrowing.FindWidening(new TenantModelSettings { Quotas = new TenantQuotas { TokensPerDay = 10 } }, Limits, new TenantQuotas { CostPerDay = 1 })
            .Should().BeEmpty();

    [Fact]
    public void Stored_connections_are_dropped_when_the_deployment_closes_them_and_lose_insecure_transport_when_it_is_withdrawn()
    {
        var (closed, closedClamps) = SettingsNarrowing.Narrow(new TenantModelSettings { Connections = Own() }, Closed);
        closed.Connections.Should().BeEmpty();
        closedClamps.Should().Equal("Connections:mine");

        var (secured, securedClamps) = SettingsNarrowing.Narrow(new TenantModelSettings { Connections = Own(insecure: true) }, Limits);
        secured.Connections["mine"].AllowInsecureTransport.Should().BeFalse();
        secured.Connections["mine"].Provider.Should().Be("p");
        securedClamps.Should().Equal("Connections:mine:AllowInsecureTransport");

        var (kept, keptClamps) = SettingsNarrowing.Narrow(new TenantModelSettings { Connections = Own(insecure: true) }, Limits with { AllowTenantInsecureTransport = true });
        kept.Connections["mine"].AllowInsecureTransport.Should().BeTrue();
        keptClamps.Should().BeEmpty();
    }

    [Fact]
    public void A_rate_limit_on_a_tenants_own_connection_is_kept_as_it_is()
    {
        var stored = new TenantModelSettings { Connections = Own(), RateLimits = new Dictionary<string, ConnectionRateLimit> { ["mine"] = new(9999, 99999), ["c"] = new(50, null) } };
        var (narrowed, clamped) = SettingsNarrowing.Narrow(stored, Limits);
        narrowed.RateLimits["mine"].Should().Be(new ConnectionRateLimit(9999, 99999));
        narrowed.RateLimits["c"].Should().Be(new ConnectionRateLimit(50, null));
        clamped.Should().BeEmpty();
    }

    [Fact]
    public void Routes_and_defaults_keep_only_the_models_still_permitted_and_report_what_they_lost()
    {
        var allowed = new ModelRef("a", "m1");
        var refused = new ModelRef("b", "m2");
        var stored = new TenantModelSettings
        {
            PermittedConnections = ["a"],
            Routes = new Dictionary<string, IReadOnlyList<ModelRef>> { ["mixed"] = [refused, allowed], ["fine"] = [allowed] },
            Defaults = new Dictionary<ModelKind, ModelRef> { [ModelKind.Chat] = allowed, [ModelKind.Embedding] = refused },
        };
        var (narrowed, clamped) = SettingsNarrowing.Narrow(stored, Limits);
        narrowed.Routes["mixed"].Should().Equal(allowed);
        narrowed.Routes["fine"].Should().Equal(allowed);
        narrowed.Defaults.Should().ContainKey(ModelKind.Chat).And.NotContainKey(ModelKind.Embedding);
        clamped.Should().Equal("Routes:mixed", "Defaults");
    }

    [Fact]
    public void Settings_within_every_limit_come_back_unchanged_with_nothing_clamped()
    {
        var stored = new TenantModelSettings { RetentionDays = 100, RateLimits = new Dictionary<string, ConnectionRateLimit> { ["c"] = new(10, 10) } };
        var (narrowed, clamped) = SettingsNarrowing.Narrow(stored, Limits);
        clamped.Should().BeEmpty();
        narrowed.RetentionDays.Should().Be(100);
        narrowed.RateLimits["c"].Should().Be(new ConnectionRateLimit(10, 10));
    }
}

[Trait("Category", "Component")]
public sealed class RetryAndFallbackTelemetryTests
{
    /// <summary>The measurements of one host's meter: the meter's scope is the host's own <see cref="GatewayTelemetry"/>.</summary>
    private sealed class Measurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value, Dictionary<string, object?> Tags)> _all = [];

        public Measurements(GatewayTelemetry telemetry)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, telemetry))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i.Name, v, tags));
            _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i.Name, v, tags));
            _listener.Start();
        }

        public IReadOnlyList<(double Value, Dictionary<string, object?> Tags)> Of(string name)
        {
            lock (_all)
            {
                return [.. _all.Where(m => m.Name == name).Select(m => (m.Value, m.Tags))];
            }
        }

        public void Dispose() => _listener.Dispose();

        private void Add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>();
            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            lock (_all)
            {
                _all.Add((name, value, copy));
            }
        }
    }

    // The collector listens to the whole process, and other tests retry and fall back in parallel: only this test's trace counts.
    private static IEnumerable<ActivityEvent> Events(TestSupport.ActivityCollector spans, Activity root, string name) =>
        spans.Activities.Where(a => a.TraceId == root.TraceId).SelectMany(a => a.Events).Where(e => e.Name == name);

    [Fact]
    public async Task A_retry_counts_the_failed_attempt_and_the_retry_by_error_type_and_marks_the_span()
    {
        using var spans = new TestSupport.ActivityCollector();
        await using var host = await Resilience.Host(ScriptedResponse.Failing(Resilience.Unavailable()), ScriptedResponse.WithText("ok")).BuildAsync();
        using var measurements = new Measurements(host.Services.GetRequiredService<GatewayTelemetry>());
        using var root = new Activity("test").Start();
        await host.Time.Drive((await host.ChatAsync("chat-1")).GetResponseAsync("x"));

        measurements.Of("prism.gateway.model.errors").Should().ContainSingle().Which.Tags["error.type"].Should().Be(GatewayErrorCodes.Unavailable);
        measurements.Of("prism.gateway.model.retries").Should().ContainSingle().Which.Tags["error.type"].Should().Be(GatewayErrorCodes.Unavailable);
        measurements.Of("prism.gateway.model.fallbacks").Should().BeEmpty("a call with one model never falls back");
        var retry = Events(spans, root, GatewayTelemetryNames.RetryEvent).Should().ContainSingle().Which;
        retry.Tags.Should().Contain(new KeyValuePair<string, object?>("error.type", GatewayErrorCodes.Unavailable));
        retry.Tags.Should().Contain(t => t.Key == "prism.gateway.retry.delay_ms");
    }

    [Fact]
    public async Task A_fallback_is_counted_by_error_type_and_the_span_names_both_models()
    {
        using var spans = new TestSupport.ActivityCollector();
        await using var host = await GatewayTestHost.Create()
            .WithServices(s => s.AddSingleton<IRetryRandom>(new TestSupport.FixedRandom(0)))
            .WithSetting("Retry:MaxAttempts", "1")
            .WithModels(p =>
            {
                p.AddChatModel("a", new ScriptedChatClient(ScriptedResponse.Failing(new ModelUnavailableException("503", new ModelRef("scripted", "a")))));
                p.AddChatModel("b", new ScriptedChatClient(ScriptedResponse.WithText("b")));
            })
            .WithSetting("Routes:main:0", "scripted/a").WithSetting("Routes:main:1", "scripted/b").BuildAsync();
        using var measurements = new Measurements(host.Services.GetRequiredService<GatewayTelemetry>());
        var client = await host.Gateway.GetChatClientAsync(host.Request("x") with { Target = new ModelTarget.Route("main") }, default);
        using var root = new Activity("test").Start();
        (await client.GetResponseAsync("x")).Text.Should().Be("b");

        var fallback = measurements.Of("prism.gateway.model.fallbacks").Should().ContainSingle().Which;
        fallback.Value.Should().Be(1);
        fallback.Tags["error.type"].Should().Be(GatewayErrorCodes.Unavailable);
        var marked = Events(spans, root, GatewayTelemetryNames.FallbackEvent).Should().ContainSingle().Which;
        marked.Tags.Should().Contain(new KeyValuePair<string, object?>("prism.gateway.fallback.from", "scripted/a"));
        marked.Tags.Should().Contain(new KeyValuePair<string, object?>("prism.gateway.fallback.to", "scripted/b"));
        marked.Tags.Should().Contain(new KeyValuePair<string, object?>("error.type", GatewayErrorCodes.Unavailable));
    }
}

[Trait("Category", "Component")]
public sealed class FallbackServiceTests
{
    [Fact]
    public async Task A_route_client_answers_for_itself_and_otherwise_asks_its_first_model()
    {
        await using var host = await GatewayTestHost.Create()
            .WithModels(p =>
            {
                p.AddChatModel("a", new ScriptedChatClient(ScriptedResponse.WithText("a")));
                p.AddChatModel("b", new ScriptedChatClient(ScriptedResponse.WithText("b")));
            })
            .WithSetting("Routes:main:0", "scripted/a").WithSetting("Routes:main:1", "scripted/b").BuildAsync();
        var client = await host.Gateway.GetChatClientAsync(host.Request("x") with { Target = new ModelTarget.Route("main") }, default);
        client.GetService(typeof(FallbackChatClient)).Should().BeOfType<FallbackChatClient>();
        client.GetService(typeof(FallbackChatClient), "a key").Should().BeNull("a keyed request is the first model's to answer");
        client.GetService<ChatClientMetadata>().Should().NotBeNull("the first model describes the route");
    }
}
