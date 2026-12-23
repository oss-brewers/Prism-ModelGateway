using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Prism.Gateway.Server;

/// <summary>The error object of OpenAI's API, with the stable code in <c>error.code</c> and <c>retryable</c> beside it; the status by code
/// (design 07, section 7).</summary>
public static class GatewayHttpErrors
{
    /// <summary>The status of a stable code.</summary>
    /// <param name="code">The code.</param>
    /// <returns>The HTTP status.</returns>
    public static int StatusOf(string code) => code switch
    {
        GatewayErrorCodes.AuthFailed => StatusCodes.Status502BadGateway,
        GatewayErrorCodes.RateLimited or GatewayErrorCodes.QuotaExceeded => StatusCodes.Status429TooManyRequests,
        GatewayErrorCodes.Timeout => StatusCodes.Status504GatewayTimeout,
        GatewayErrorCodes.Unavailable or GatewayErrorCodes.BadResponse => StatusCodes.Status502BadGateway,
        GatewayErrorCodes.BadRequest or GatewayErrorCodes.CapabilityMissing or GatewayErrorCodes.Configuration or GatewayErrorCodes.SettingsExceedDeployment => StatusCodes.Status400BadRequest,
        GatewayErrorCodes.ModelUnknown or GatewayErrorCodes.ConnectionUnknown or GatewayErrorCodes.RouteUnknown => StatusCodes.Status404NotFound,
        GatewayErrorCodes.NotPermitted or GatewayErrorCodes.Forbidden or GatewayErrorCodes.EndpointBlocked => StatusCodes.Status403Forbidden,
        GatewayErrorCodes.GatewayUnavailable => StatusCodes.Status503ServiceUnavailable,
        GatewayErrorCodes.SettingsVersionConflict => StatusCodes.Status412PreconditionFailed,
        _ => StatusCodes.Status500InternalServerError,
    };

    /// <summary>The body of an error.</summary>
    /// <param name="code">The stable code.</param>
    /// <param name="message">A message with no credential and no content.</param>
    /// <param name="retryable">Whether a later call can succeed.</param>
    /// <returns>The JSON.</returns>
    public static JsonObject Body(string code, string message, bool retryable) => new()
    {
        ["error"] = new JsonObject
        {
            ["message"] = message,
            ["type"] = code.Split('.')[0] + "_error",
            ["code"] = code,
            ["param"] = null,
            ["retryable"] = retryable,
        },
    };

    /// <summary>Writes the response for an exception, or returns false when the exception is not one the server answers.</summary>
    /// <param name="context">The request.</param>
    /// <param name="exception">The exception.</param>
    /// <returns>Whether a response was written.</returns>
    public static async Task<bool> TryWriteAsync(HttpContext context, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (status, code, message, retryable, retryAfter) = exception switch
        {
            ModelException m => (StatusOf(m.Code), m.Code, m.Message, m.Retryable, m.RetryAfter),
            WireFormatException w => (StatusCodes.Status400BadRequest, GatewayErrorCodes.BadRequest, w.Message, false, (TimeSpan?)null),
            ArgumentException a => (StatusCodes.Status400BadRequest, GatewayErrorCodes.BadRequest, a.Message, false, null),
            System.Text.Json.JsonException => (StatusCodes.Status400BadRequest, GatewayErrorCodes.BadRequest, "The request body is not valid JSON.", false, null),
            FormatException f => (StatusCodes.Status400BadRequest, GatewayErrorCodes.BadRequest, f.Message, false, null),
            _ => (0, string.Empty, string.Empty, false, null),
        };
        if (status == 0 || context.Response.HasStarted)
        {
            return false;
        }

        await WriteAsync(context, status, code, message, retryable, retryAfter);
        return true;
    }

    /// <summary>Writes an error response.</summary>
    /// <param name="context">The request.</param>
    /// <param name="status">The status.</param>
    /// <param name="code">The stable code.</param>
    /// <param name="message">The message.</param>
    /// <param name="retryable">Whether a later call can succeed.</param>
    /// <param name="retryAfter">When to retry.</param>
    /// <returns>A task.</returns>
    public static Task WriteAsync(HttpContext context, int status, string code, string message, bool retryable, TimeSpan? retryAfter = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.StatusCode = status;
        if (status == StatusCodes.Status429TooManyRequests)
        {
            context.Response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling((retryAfter ?? TimeSpan.FromSeconds(1)).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(Body(code, message, retryable).ToJsonString(), context.RequestAborted);
    }
}
