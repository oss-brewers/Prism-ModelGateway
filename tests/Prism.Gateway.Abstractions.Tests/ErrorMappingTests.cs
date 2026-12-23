using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using Prism.Gateway.Providers;

namespace Prism.Gateway.Abstractions.Tests;

/// <summary>GW-PRV-6, GW-EXT-3: the shared error table of design 03 §10, row by row, the retry time from each header form, and safe messages.</summary>
[Trait("Category", "Unit")]
public sealed class ErrorMappingTests
{
    private static readonly ModelRef Model = new("vendor", "model-1");

    public static TheoryData<int, Type, string, bool> StatusRows => new()
    {
        { 401, typeof(ModelAuthenticationException), GatewayErrorCodes.AuthFailed, false },
        { 403, typeof(ModelAuthenticationException), GatewayErrorCodes.AuthFailed, false },
        { 429, typeof(ModelThrottledException), GatewayErrorCodes.RateLimited, true },
        { 408, typeof(ModelTimeoutException), GatewayErrorCodes.Timeout, true },
        { 504, typeof(ModelTimeoutException), GatewayErrorCodes.Timeout, true },
        { 500, typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable, true },
        { 502, typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable, true },
        { 503, typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable, true },
        { 529, typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable, true },
        { 400, typeof(ModelRequestException), GatewayErrorCodes.BadRequest, false },
        { 404, typeof(ModelRequestException), GatewayErrorCodes.BadRequest, false },
        { 413, typeof(ModelRequestException), GatewayErrorCodes.BadRequest, false },
        { 422, typeof(ModelRequestException), GatewayErrorCodes.BadRequest, false },
        { 418, typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable, true }, // anything else
    };

    [Theory]
    [MemberData(nameof(StatusRows))]
    public void Each_status_row_maps_to_its_exception_code_and_retryable_value(int status, Type exception, string code, bool retryable)
    {
        var mapped = new ProviderErrorMap("vendor").Map(new ProviderFailure(status, RequestId: "req-1", Detail: "context_length_exceeded"), Model);

        mapped.Should().BeOfType(exception);
        (mapped.Code, mapped.Retryable).Should().Be((code, retryable));
        mapped.ProviderRequestId.Should().Be("req-1");
        mapped.Detail.Should().Be("context_length_exceeded");
    }

    [Fact]
    public void A_provider_error_type_is_read_before_the_status()
    {
        var map = new ProviderErrorMap("vendor").MapType("overloaded_error", (message, model, failure) => new ModelThrottledException(message, model, failure.RetryAfter));

        var mapped = map.Map(new ProviderFailure(500, "overloaded_error") { RetryAfter = TimeSpan.FromSeconds(3) }, Model);

        mapped.Should().BeOfType<ModelThrottledException>().Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(3));
        map.Map(new ProviderFailure(500, "some_other_error"), Model).Should().BeOfType<ModelUnavailableException>("an unmapped type falls back to the status");
    }

    public static TheoryData<string, Type, string> TransportRows => new()
    {
        { "socket", typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable },
        { "http-no-status", typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable },
        { "http-429", typeof(ModelThrottledException), GatewayErrorCodes.RateLimited },
        { "io", typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable },
        { "timeout", typeof(ModelTimeoutException), GatewayErrorCodes.Timeout },
        { "json", typeof(ModelResponseException), GatewayErrorCodes.BadResponse },
        { "format", typeof(ModelResponseException), GatewayErrorCodes.BadResponse },
        { "unknown", typeof(ModelUnavailableException), GatewayErrorCodes.Unavailable },
    };

    [Theory]
    [MemberData(nameof(TransportRows))]
    public void A_failure_with_no_status_maps_by_its_kind(string kind, Type exception, string code)
    {
        Exception thrown = kind switch
        {
            "socket" => new SocketException((int)SocketError.HostNotFound),
            "http-no-status" => new HttpRequestException("reset"),
            "http-429" => new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests),
            "io" => new IOException("broken pipe"),
            "timeout" => new TimeoutException(),
            "json" => new System.Text.Json.JsonException("bad"),
            "format" => new FormatException(),
            _ => new InvalidOperationException("an SDK's own exception"),
        };

        var mapped = new ProviderErrorMap("vendor").MapTransport(thrown, Model);

        mapped.Should().BeOfType(exception);
        mapped.Code.Should().Be(code);
    }

    [Fact]
    public void An_unknown_failure_is_unavailable_with_the_sdks_exception_inside_and_a_gateway_exception_passes_unchanged()
    {
        var sdk = new InvalidOperationException("an SDK's own exception");
        var map = new ProviderErrorMap("vendor");

        var mapped = map.MapTransport(sdk, Model);
        mapped.Should().BeOfType<ModelUnavailableException>().Which.InnerException.Should().BeSameAs(sdk);
        map.Map(new ProviderFailure(599), Model, sdk).InnerException.Should().BeSameAs(sdk);

        var already = new ModelRequestException("400", Model);
        map.MapTransport(already, Model).Should().BeSameAs(already);
    }

    [Fact]
    public void RetryAfter_is_read_from_each_header_form()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 15, 12, 0, 0, TimeSpan.Zero));
        static HttpResponseHeaders Headers(Action<HttpResponseHeaders> set)
        {
            using var response = new HttpResponseMessage();
            set(response.Headers);
            return response.Headers;
        }

        ProviderErrorMap.ReadRetryAfter(Headers(h => h.TryAddWithoutValidation("retry-after-ms", "1500")), time).Should().Be(TimeSpan.FromMilliseconds(1500));
        ProviderErrorMap.ReadRetryAfter(Headers(h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7))), time).Should().Be(TimeSpan.FromSeconds(7));
        ProviderErrorMap.ReadRetryAfter(Headers(h => h.RetryAfter = new RetryConditionHeaderValue(time.GetUtcNow().AddSeconds(20))), time).Should().Be(TimeSpan.FromSeconds(20));
        ProviderErrorMap.ReadRetryAfter(Headers(h => h.RetryAfter = new RetryConditionHeaderValue(time.GetUtcNow().AddSeconds(-20))), time).Should().Be(TimeSpan.Zero, "a date in the past means now");
        ProviderErrorMap.ReadRetryAfter(Headers(h => h.TryAddWithoutValidation("anthropic-ratelimit-requests-reset", "2027-03-15T12:00:30Z")), time).Should().Be(TimeSpan.FromSeconds(30));
        ProviderErrorMap.ReadRetryAfter(Headers(h => h.TryAddWithoutValidation("x-ratelimit-reset-requests", "2027-03-15T12:01:00Z")), time).Should().Be(TimeSpan.FromMinutes(1));
        ProviderErrorMap.ReadRetryAfter(Headers(_ => { }), time).Should().BeNull();
        ProviderErrorMap.ReadRetryAfter(null, time).Should().BeNull();

        ProviderErrorMap.ParseRetryAfter("12", time).Should().Be(TimeSpan.FromSeconds(12));
        ProviderErrorMap.ParseRetryAfter("Mon, 15 Mar 2027 12:00:05 GMT", time).Should().Be(TimeSpan.FromSeconds(5));
        ProviderErrorMap.ParseRetryAfter(" ", time).Should().BeNull();
        ProviderErrorMap.ParseRetryAfter("soon", time).Should().BeNull();

        var throttled = new ProviderErrorMap("vendor") { Time = time }.Map(new ProviderFailure(429, Headers: Headers(h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(9)))), Model);
        throttled.Should().BeOfType<ModelThrottledException>().Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(9));
    }

    [Fact]
    public void The_message_names_the_provider_model_status_and_type_and_holds_no_credential_and_no_prompt()
    {
        const string Secret = "sk-live-0123456789abcdef";
        const string Prompt = "PROMPT-MARKER tell me a secret";
        var sdk = new InvalidOperationException($"request failed: Authorization: Bearer {Secret}; body: {Prompt}");

        var mapped = new ProviderErrorMap("vendor").Map(new ProviderFailure(401, "invalid_api_key"), Model, sdk);
        var transport = new ProviderErrorMap("vendor").MapTransport(sdk, Model);

        mapped.Message.Should().Contain("vendor").And.Contain("vendor/model-1").And.Contain("401").And.Contain("invalid_api_key");
        foreach (var message in new[] { mapped.Message, transport.Message })
        {
            message.Should().NotContain(Secret).And.NotContain("PROMPT-MARKER");
        }
    }
}
