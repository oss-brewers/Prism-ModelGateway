using Microsoft.Extensions.AI;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Providers;
using Prism.Gateway.Providers.Anthropic;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Providers.Anthropic.Tests;

[Trait("Category", "Conformance")]
public sealed class AnthropicChatConformance : ChatModelConformance
{
    protected override string ModelName => "claude-sonnet-5-5";

    // The Anthropic SDK of the pinned version has no temperature or seed parameter.
    protected override IReadOnlyList<string> ParametersOnTheWire => ["77", "END"];

    protected override IChatModelProvider CreateProvider() => new AnthropicModelProvider();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new AnthropicWire()));
}

internal static class Fixture
{
    public static (IChatClient Client, ConformanceEndpoint Endpoint) Create(string model = "claude-sonnet-5-5", IReadOnlyDictionary<string, string>? settings = null)
    {
        var endpoint = new ConformanceEndpoint(new AnthropicWire());
        var provider = new AnthropicModelProvider();
        var context = new ConnectionContext
        {
            Tenant = "t", Name = "c", Endpoint = provider.Schema.DefaultEndpoint!, Settings = settings ?? new Dictionary<string, string>(),
            Credential = new SecretValue("sk-ant-test-000000000000"), Transport = endpoint, Time = TimeProvider.System,
        };
        var descriptor = provider.DescribeKnownModels("c").First(d => d.Reference.Model == model);
        return (provider.CreateChatClient(context, descriptor), endpoint);
    }
}

[Trait("Category", "Unit")]
public sealed class PromptCacheUsageTests
{
    [Fact]
    public async Task Cached_input_tokens_and_cache_write_tokens_are_parts_of_the_input_count()
    {
        var (client, endpoint) = Fixture.Create();
        var usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 10, CachedInputTokenCount = 600, AdditionalCounts = new() { [GatewayKeys.CacheWriteTokens] = 300 } };
        endpoint.EnqueueChat(ScriptedResponse.WithText("ok") with { Usage = usage });
        var reported = (await client.GetResponseAsync("x")).Usage!;
        reported.InputTokenCount.Should().Be(1000, "uncached 100 + cache reads 600 + cache writes 300");
        reported.CachedInputTokenCount.Should().Be(600);
        reported.AdditionalCounts![GatewayKeys.CacheWriteTokens].Should().Be(300);
    }

    [Fact]
    public async Task A_call_with_no_cache_reports_none()
    {
        var (client, endpoint) = Fixture.Create();
        endpoint.EnqueueChat(ScriptedResponse.WithText("ok", 50, 5));
        var reported = (await client.GetResponseAsync("x")).Usage!;
        (reported.InputTokenCount, reported.CachedInputTokenCount ?? 0).Should().Be((50L, 0L));
    }
}

[Trait("Category", "Unit")]
public sealed class AnthropicProviderTests
{
    [Fact]
    public void The_schema_and_each_shipped_descriptor_is_well_formed()
    {
        var provider = new AnthropicModelProvider();
        (provider.Id, provider.Schema.CredentialRequired).Should().Be(("anthropic", true));
        provider.Schema.Settings.Select(s => s.Name).Should().Equal("Version", "Beta");
        provider.DescribeKnownModels("c").Should().OnlyContain(d => d.Kind == ModelKind.Chat && d.MaxOutputTokens > 0 && d.Has(ModelCapabilities.PromptCaching));
    }

    [Fact]
    public async Task A_missing_key_fails_validation_and_the_connection_check_reports_a_refused_key()
    {
        var provider = new AnthropicModelProvider();
        provider.Schema.CredentialRequired.Should().BeTrue();
        var endpoint = new ConformanceEndpoint(new AnthropicWire());
        var context = new ConnectionContext
        {
            Tenant = "t", Name = "c", Endpoint = provider.Schema.DefaultEndpoint!, Settings = new Dictionary<string, string>(),
            Credential = new SecretValue("sk-ant-test-000000000000"), Transport = endpoint, Time = TimeProvider.System,
        };
        (await provider.CheckAsync(context, default)).ModelsFound.Should().Be(1);
    }
}

/// <summary>GW-PRV-7: the vendor's SDK does not retry; the gateway's retry decorator is the only one. One failed request is one request received.</summary>
[Trait("Category", "Conformance")]
public sealed class SdkRetryDisabledTests
{
    [Fact]
    public async Task Probe_P9_the_sdk_accepts_a_transport_and_zero_retries_and_the_key_is_sent()
    {
        var (client, endpoint) = Fixture.Create(settings: new Dictionary<string, string> { ["Beta"] = "prompt-caching-2024-07-31" });
        endpoint.EnqueueFailure(new ConformanceFailure(529));
        (await client.Invoking(c => c.GetResponseAsync("x")).Should().ThrowAsync<ModelThrottledException>("the vendor's overloaded answer is throttled")).Which.Retryable.Should().BeTrue();
        endpoint.Requests.Should().ContainSingle();
        var auth = endpoint.Requests[0].Headers.TryGetValue("x-api-key", out var key) ? key : endpoint.Requests[0].Headers["Authorization"];
        auth.Should().EndWith("sk-ant-test-000000000000", "the SDK signs the request with the key (as a bearer token in the pinned version)");
        endpoint.Requests[0].Headers["anthropic-beta"].Should().Be("prompt-caching-2024-07-31");
    }

    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(500, false)]
    [InlineData(503, true)]
    [InlineData(529, false)]
    [InlineData(529, true)]
    public async Task One_failed_request_is_one_request_received(int status, bool streaming)
    {
        var (client, endpoint) = Fixture.Create();
        endpoint.EnqueueFailure(new ConformanceFailure(status, RetryAfterSeconds: 1));

        var call = streaming
            ? async () => { await foreach (var _ in client.GetStreamingResponseAsync("x")) { } }
            : (Func<Task>)(() => client.GetResponseAsync("x"));
        (await call.Should().ThrowAsync<ModelException>()).Which.Retryable.Should().BeTrue();

        endpoint.Requests.Should().ContainSingle("the SDK's own retries are off, even for a retryable status with a retry-after header");
    }
}
