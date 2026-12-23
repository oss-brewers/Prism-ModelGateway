using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Providers;

/// <summary>A failure of a provider, in the terms the error table reads (design 03, section 10).</summary>
/// <param name="Status">The HTTP status, where there was a response.</param>
/// <param name="ErrorType">The provider's error type, such as <c>overloaded_error</c>.</param>
/// <param name="Headers">The response headers, for the retry time.</param>
/// <param name="RequestId">The provider's request identifier.</param>
/// <param name="Detail">A stable reason, such as <c>context_length_exceeded</c>.</param>
public sealed record ProviderFailure(int? Status, string? ErrorType = null, HttpResponseHeaders? Headers = null, string? RequestId = null, string? Detail = null)
{
    /// <summary>A retry time from <c>retry-after</c>, <c>retry-after-ms</c>, or a provider's reset headers.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>A table from status and provider error type to a <see cref="ModelException"/>, so that each provider package's mapping is data with a
/// test for each row (design 03, section 10). Only the first seven exceptions of the error model come out of it.</summary>
public sealed class ProviderErrorMap
{
    private readonly Dictionary<string, Func<string, ModelRef?, ProviderFailure, ModelException>> _types = new(StringComparer.Ordinal);

    /// <summary>The provider's identifier, for messages.</summary>
    public string Provider { get; }

    /// <summary>The clock that dated retry headers are read against.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Creates a map with the rows every provider shares.</summary>
    /// <param name="provider">The provider's identifier.</param>
    public ProviderErrorMap(string provider) => Provider = provider;

    /// <summary>Maps a provider's error type to an exception, before the status is read.</summary>
    /// <param name="errorType">The provider's error type.</param>
    /// <param name="factory">Makes the exception from a safe message, the model and the failure.</param>
    /// <returns>This map.</returns>
    public ProviderErrorMap MapType(string errorType, Func<string, ModelRef?, ProviderFailure, ModelException> factory)
    {
        _types[errorType] = factory;
        return this;
    }

    /// <summary>The exception of a failure.</summary>
    /// <param name="failure">The failure.</param>
    /// <param name="model">The model.</param>
    /// <param name="inner">The SDK's exception.</param>
    /// <returns>A gateway exception.</returns>
    public ModelException Map(ProviderFailure failure, ModelRef? model, Exception? inner = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var retryAfter = failure.RetryAfter ?? ReadRetryAfter(failure.Headers, Time);
        var message = Message(failure, model);
        ModelException mapped;
        if (failure.ErrorType is not null && _types.TryGetValue(failure.ErrorType, out var byType))
        {
            mapped = byType(message, model, failure with { RetryAfter = retryAfter });
        }
        else
        {
            mapped = failure.Status switch
            {
                401 or 403 => new ModelAuthenticationException(message, model, inner),
                429 => new ModelThrottledException(message, model, retryAfter, inner),
                408 or 504 => new ModelTimeoutException(message, model, inner),
                500 or 502 or 503 or 529 => new ModelUnavailableException(message, model, retryAfter, inner),
                400 or 404 or 413 or 422 => new ModelRequestException(message, model, inner),
                _ => new ModelUnavailableException(message, model, retryAfter, inner),
            };
        }

        return Stamp(mapped, failure);
    }

    /// <summary>The exception of an exception that carries no status: a connection that failed, a body that could not be read, a timeout.</summary>
    /// <param name="exception">The exception.</param>
    /// <param name="model">The model.</param>
    /// <returns>A gateway exception.</returns>
    public ModelException MapTransport(Exception exception, ModelRef? model)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            ModelException already => already,
            HttpRequestException { StatusCode: { } status } http => Map(new ProviderFailure((int)status), model, http),
            HttpRequestException or SocketException or IOException => new ModelUnavailableException($"{Provider}: the connection to the provider failed.", model, null, exception),
            TimeoutException => new ModelTimeoutException($"{Provider}: the provider did not answer in time.", model, exception),
            System.Text.Json.JsonException or FormatException => new ModelResponseException($"{Provider}: the provider's response could not be read.", model, exception),
            _ => new ModelUnavailableException($"{Provider}: the call failed ({exception.GetType().Name}).", model, null, exception),
        };
    }

    /// <summary>Reads a retry time from the headers a provider sends.</summary>
    /// <param name="headers">The headers.</param>
    /// <param name="time">The clock; the system's when null.</param>
    /// <returns>The time, or null.</returns>
    public static TimeSpan? ReadRetryAfter(HttpResponseHeaders? headers, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        if (headers is null)
        {
            return null;
        }

        if (headers.TryGetValues("retry-after-ms", out var ms) && double.TryParse(ms.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds))
        {
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        if (headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return delta;
            }

            if (retryAfter.Date is { } date)
            {
                return date - now > TimeSpan.Zero ? date - now : TimeSpan.Zero;
            }
        }

        foreach (var name in new[] { "anthropic-ratelimit-requests-reset", "x-ratelimit-reset-requests" })
        {
            if (headers.TryGetValues(name, out var values) && DateTimeOffset.TryParse(values.FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var reset))
            {
                var wait = reset - now;
                return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
            }
        }

        return null;
    }

    /// <summary>Reads a retry time from a raw header value: seconds, or an HTTP date.</summary>
    /// <param name="value">The value.</param>
    /// <param name="time">The clock; the system's when null.</param>
    /// <returns>The time, or null.</returns>
    public static TimeSpan? ParseRetryAfter(string? value, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date - (time ?? TimeProvider.System).GetUtcNow() : null;
    }

    private string Message(ProviderFailure failure, ModelRef? model) =>
        $"{Provider}: the provider refused the call to '{model?.ToString() ?? "unknown"}'" +
        (failure.Status is { } status ? $" with status {status}" : string.Empty) +
        (failure.ErrorType is { } type ? $" ({type})" : string.Empty) + ".";

    private static ModelException Stamp(ModelException exception, ProviderFailure failure)
    {
        exception.ProviderRequestId ??= failure.RequestId;
        exception.Detail ??= failure.Detail;
        return exception;
    }
}

/// <summary>The base of a provider's outermost chat decorator: catches every exception of the SDK, applies the map, and lets the caller's
/// cancellation pass. No exception of an SDK escapes a provider package (GW-PRV-6). A stream that breaks after its first update is
/// <see cref="ModelResponseException"/>; before it, <see cref="ModelUnavailableException"/>.</summary>
public abstract class ErrorMappingChatClientBase : DelegatingChatClient
{
    /// <summary>Creates the decorator.</summary>
    /// <param name="inner">The SDK's client.</param>
    /// <param name="model">The model.</param>
    protected ErrorMappingChatClientBase(IChatClient inner, ModelRef model)
        : base(inner) => Model = model;

    /// <summary>The model.</summary>
    protected ModelRef Model { get; }

    /// <summary>Maps an exception of the SDK.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>A gateway exception.</returns>
    protected abstract ModelException Map(Exception exception);

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ModelException)
        {
            throw Map(ex);
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        var delivered = false;
        var finished = false;
        try
        {
            while (true)
            {
                ChatResponseUpdate update;
                Exception? failure = null;
                try
                {
                    enumerator ??= base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                    if (!await enumerator.MoveNextAsync())
                    {
                        break;
                    }

                    update = enumerator.Current;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failure = ex;
                    update = null!;
                }

                if (failure is not null)
                {
                    var mapped = failure as ModelException ?? Map(failure);
                    if (delivered && mapped is ModelUnavailableException or ModelTimeoutException)
                    {
                        throw new ModelResponseException($"The stream of '{Model}' broke after its first update.", Model, failure);
                    }

                    if (!delivered && mapped is ModelResponseException)
                    {
                        throw new ModelUnavailableException($"The stream of '{Model}' broke before its first update.", Model, null, failure);
                    }

                    throw mapped;
                }

                delivered = true;
                finished |= update.FinishReason is not null;
                yield return update;
            }

            // An SDK may complete a stream that the connection cut off: a complete stream carries a finish reason (GW-RES-7).
            if (!delivered)
            {
                throw new ModelUnavailableException($"The stream of '{Model}' ended before its first update.", Model);
            }

            if (!finished)
            {
                throw new ModelResponseException($"The stream of '{Model}' ended without a finish reason: the answer was cut off.", Model);
            }
        }
        finally
        {
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync();
            }
        }
    }
}

/// <summary>The embedding counterpart of <see cref="ErrorMappingChatClientBase"/>.</summary>
public abstract class ErrorMappingEmbeddingGeneratorBase : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>Creates the decorator.</summary>
    /// <param name="inner">The SDK's generator.</param>
    /// <param name="model">The model.</param>
    protected ErrorMappingEmbeddingGeneratorBase(IEmbeddingGenerator<string, Embedding<float>> inner, ModelRef model)
        : base(inner) => Model = model;

    /// <summary>The model.</summary>
    protected ModelRef Model { get; }

    /// <summary>Maps an exception of the SDK.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>A gateway exception.</returns>
    protected abstract ModelException Map(Exception exception);

    /// <inheritdoc />
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GenerateAsync(values, options, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ModelException)
        {
            throw Map(ex);
        }
    }
}

/// <summary>Helpers for provider packages: an <see cref="HttpClient"/> over the gateway's transport, and the connection check.</summary>
public static class ProviderHttp
{
    /// <summary>An HTTP client over the transport the gateway gave. It does not dispose the transport, and its own timeout is infinite:
    /// the gateway times an attempt out (GW-PRV-7).</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>A client.</returns>
    public static HttpClient CreateClient(ConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
#pragma warning disable RS0030 // The client wraps the gateway's own transport, which is the point of the rule.
        return new HttpClient(connection.Transport, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = connection.Endpoint };
#pragma warning restore RS0030
    }

    /// <summary>Runs the cheapest authenticated request and turns the outcome into a <see cref="ConnectionCheck"/>. A failure is a result.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="map">The provider's error map.</param>
    /// <param name="listModels">Lists the models.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>The result.</returns>
    public static async ValueTask<ConnectionCheck> CheckAsync(ConnectionContext connection, ProviderErrorMap map, Func<CancellationToken, Task<int>> listModels, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(listModels);
        var start = connection.Time.GetTimestamp();
        try
        {
            var count = await listModels(ct);
            return new ConnectionCheck { Connection = connection.Name, Reachable = true, Authenticated = true, ModelsFound = count, Duration = connection.Time.GetElapsedTime(start) };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var mapped = ex as ModelException ?? map.MapTransport(ex, null);
            return new ConnectionCheck
            {
                Connection = connection.Name,
                Reachable = mapped is not (ModelUnavailableException or ModelTimeoutException),
                Authenticated = false,
                ErrorCode = mapped.Code,
                Detail = SecretMasker.Mask(mapped.Message),
                Duration = connection.Time.GetElapsedTime(start),
            };
        }
    }

    /// <summary>The status of an HTTP exception, where it has one.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The status.</returns>
    public static int? StatusOf(Exception exception) => exception is HttpRequestException { StatusCode: HttpStatusCode status } ? (int)status : null;
}

/// <summary>Keeps the headers of a call's failed response, for a client library that does not expose them, so that the error map can read the retry
/// time. A provider's decorator calls <see cref="Begin"/> at the start of each call; the handler writes into the holder of that call.</summary>
public sealed class FailedResponseObserver : DelegatingHandler
{
    private static readonly AsyncLocal<Holder?> Current = new();

    /// <summary>Creates the observer over the gateway's transport, which it does not dispose.</summary>
    /// <param name="transport">The transport.</param>
    public FailedResponseObserver(HttpMessageHandler transport)
        : base(transport)
    {
    }

    /// <summary>Starts a call: its failed response's headers go to a holder of its own.</summary>
    public static void Begin() => Current.Value = new Holder();

    /// <summary>The headers of the current call's failed response, or null.</summary>
    public static HttpResponseHeaders? LastFailureHeaders => Current.Value?.Headers;

    /// <summary>The status of the current call's failed response, or null.</summary>
    public static int? LastFailureStatus => Current.Value?.Status;

    /// <summary>An HTTP client over the observer, with no timeout of its own.</summary>
    /// <param name="baseAddress">The endpoint.</param>
    /// <returns>The client.</returns>
    public HttpClient CreateClient(Uri? baseAddress = null)
    {
#pragma warning disable RS0030 // The client wraps the gateway's own transport.
        return new HttpClient(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = baseAddress };
#pragma warning restore RS0030
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && Current.Value is { } holder)
        {
            holder.Headers = response.Headers;
            holder.Status = (int)response.StatusCode;
        }

        return response;
    }

#pragma warning disable CA2215 // The gateway's transport outlives every client; it is not disposed here.
    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
    }
#pragma warning restore CA2215

    private sealed class Holder
    {
        public HttpResponseHeaders? Headers { get; set; }

        public int? Status { get; set; }
    }
}
