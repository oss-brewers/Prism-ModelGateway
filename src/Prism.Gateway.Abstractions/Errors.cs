namespace Prism.Gateway;

/// <summary>The stable codes of the error model (design 01, section 7). A code is never removed or renamed (GW-EXT-3).</summary>
public static class GatewayErrorCodes
{
    /// <summary>The provider refused the credential.</summary>
    public const string AuthFailed = "model.auth_failed";

    /// <summary>The provider, or the gateway's own rate limit, refused for load.</summary>
    public const string RateLimited = "model.rate_limited";

    /// <summary>No answer in time, or the deadline passed.</summary>
    public const string Timeout = "model.timeout";

    /// <summary>A server error, or the connection failed.</summary>
    public const string Unavailable = "model.unavailable";

    /// <summary>The provider refused the request as invalid.</summary>
    public const string BadRequest = "model.bad_request";

    /// <summary>A response that cannot be read, or a stream that was cut off.</summary>
    public const string BadResponse = "model.bad_response";

    /// <summary>The model does not declare what the request needs.</summary>
    public const string CapabilityMissing = "model.capability_missing";

    /// <summary>The model is unknown to the tenant.</summary>
    public const string ModelUnknown = "model.unknown";

    /// <summary>The connection is unknown to the tenant.</summary>
    public const string ConnectionUnknown = "connection.unknown";

    /// <summary>The route is unknown to the tenant.</summary>
    public const string RouteUnknown = "route.unknown";

    /// <summary>The tenant may not use the model or the connection.</summary>
    public const string NotPermitted = "model.not_permitted";

    /// <summary>A tenant's quota is used up.</summary>
    public const string QuotaExceeded = "quota.exceeded";

    /// <summary>A tenant's endpoint did not pass the guard.</summary>
    public const string EndpointBlocked = "endpoint.blocked";

    /// <summary>A check could not be evaluated.</summary>
    public const string GatewayUnavailable = "gateway.unavailable";

    /// <summary>A management operation without its permission.</summary>
    public const string Forbidden = "gateway.forbidden";

    /// <summary>Invalid configuration.</summary>
    public const string Configuration = "gateway.configuration";

    /// <summary>A settings write named a version that is no longer current.</summary>
    public const string SettingsVersionConflict = "settings.version_conflict";

    /// <summary>A settings write would widen what the deployment allows.</summary>
    public const string SettingsExceedDeployment = "settings.exceeds_deployment";

    /// <summary>Every code, for the catalogue snapshot.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        AuthFailed, RateLimited, Timeout, Unavailable, BadRequest, BadResponse, CapabilityMissing,
        ModelUnknown, ConnectionUnknown, RouteUnknown, NotPermitted, QuotaExceeded, EndpointBlocked,
        GatewayUnavailable, Forbidden, Configuration, SettingsVersionConflict, SettingsExceedDeployment,
    ];
}

/// <summary>The base of every failure that crosses the gateway's public boundary.</summary>
public abstract class ModelException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">The stable code.</param>
    /// <param name="retryable">Whether a later call can succeed.</param>
    /// <param name="message">A message with no credential and no content.</param>
    /// <param name="model">The model concerned.</param>
    /// <param name="retryAfter">When to retry.</param>
    /// <param name="innerException">The cause.</param>
    protected ModelException(string code, bool retryable, string message, ModelRef? model = null, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Retryable = retryable;
        Model = model;
        RetryAfter = retryAfter;
    }

    /// <summary>The stable code.</summary>
    public string Code { get; }

    /// <summary>True: the gateway has already retried, and a later call can succeed. False: the same call will fail again.</summary>
    public bool Retryable { get; }

    /// <summary>When a retry can succeed.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The model concerned.</summary>
    public ModelRef? Model { get; }

    /// <summary>The provider's request identifier, where one was given.</summary>
    public string? ProviderRequestId { get; set; }

    /// <summary>A stable reason from the provider, such as <c>context_length_exceeded</c>.</summary>
    public string? Detail { get; set; }
}

/// <summary>The provider refused the credential.</summary>
public sealed class ModelAuthenticationException(string message, ModelRef? model = null, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.AuthFailed, false, message, model, null, innerException);

/// <summary>The provider, or the gateway's own rate limit, refused for load.</summary>
public sealed class ModelThrottledException(string message, ModelRef? model = null, TimeSpan? retryAfter = null, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.RateLimited, true, message, model, retryAfter, innerException);

/// <summary>No answer in time, or the deadline passed.</summary>
public sealed class ModelTimeoutException(string message, ModelRef? model = null, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.Timeout, true, message, model, null, innerException);

/// <summary>A server error, or the connection failed.</summary>
public sealed class ModelUnavailableException(string message, ModelRef? model = null, TimeSpan? retryAfter = null, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.Unavailable, true, message, model, retryAfter, innerException);

/// <summary>The provider refused the request as invalid.</summary>
public sealed class ModelRequestException(string message, ModelRef? model = null, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.BadRequest, false, message, model, null, innerException);

/// <summary>A response that cannot be read, or a stream that was cut off (GW-RES-7).</summary>
public sealed class ModelResponseException(string message, ModelRef? model = null, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.BadResponse, false, message, model, null, innerException);

/// <summary>The model does not declare what the request needs.</summary>
public sealed class ModelCapabilityException : ModelException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="model">The model.</param>
    /// <param name="capability">The capability it lacks.</param>
    /// <param name="message">An optional message.</param>
    public ModelCapabilityException(ModelRef model, ModelCapabilities capability, string? message = null)
        : base(GatewayErrorCodes.CapabilityMissing, false, message ?? $"The model '{model}' does not declare the capability {capability}.", model) =>
        Capability = capability;

    /// <summary>The capability that is missing.</summary>
    public ModelCapabilities Capability { get; }
}

/// <summary>The reference names nothing the tenant has. Its code is <c>model.unknown</c>, <c>connection.unknown</c> or <c>route.unknown</c>.</summary>
public sealed class ModelUnknownException(string code, string message, ModelRef? model = null)
    : ModelException(code, false, message, model);

/// <summary>The tenant may not use the model or the connection.</summary>
public sealed class ModelNotPermittedException(string message, ModelRef? model = null)
    : ModelException(GatewayErrorCodes.NotPermitted, false, message, model);

/// <summary>A quota kind.</summary>
public enum QuotaKind
{
    /// <summary>Tokens in a UTC day.</summary>
    TokensPerDay,

    /// <summary>Tokens in a UTC month.</summary>
    TokensPerMonth,

    /// <summary>Cost in a UTC day.</summary>
    CostPerDay,

    /// <summary>Cost in a UTC month.</summary>
    CostPerMonth,
}

/// <summary>A tenant's quota is used up. It names the quota and when to retry.</summary>
public sealed class QuotaExceededException : ModelException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="quota">The quota.</param>
    /// <param name="limit">The limit in force.</param>
    /// <param name="used">The use.</param>
    /// <param name="resetsAt">The start of the next period.</param>
    /// <param name="retryAfter">The time until then.</param>
    public QuotaExceededException(QuotaKind quota, decimal limit, decimal used, DateTimeOffset resetsAt, TimeSpan retryAfter)
        : base(GatewayErrorCodes.QuotaExceeded, true,
            $"The quota {quota} is used up: {used} of {limit}. It resets at {resetsAt:O}.", null, retryAfter)
    {
        Quota = quota;
        Limit = limit;
        Used = used;
        ResetsAt = resetsAt;
    }

    /// <summary>The quota.</summary>
    public QuotaKind Quota { get; }

    /// <summary>The limit in force.</summary>
    public decimal Limit { get; }

    /// <summary>The use when the call was refused.</summary>
    public decimal Used { get; }

    /// <summary>The start of the next period.</summary>
    public DateTimeOffset ResetsAt { get; }
}

/// <summary>A tenant's endpoint did not pass the guard, or no guard is registered. The message names no internal address.</summary>
public sealed class EndpointBlockedException(string connection, string reason)
    : ModelException(GatewayErrorCodes.EndpointBlocked, false, $"The endpoint of the connection '{connection}' is blocked: {reason}.")
{
    /// <summary>The connection.</summary>
    public string Connection { get; } = connection;

    /// <summary>Why it was blocked.</summary>
    public string Reason { get; } = reason;
}

/// <summary>A check could not be evaluated: settings, quota, a secret or the store (GW-SEC-9).</summary>
public sealed class GatewayUnavailableException(string message, Exception? innerException = null)
    : ModelException(GatewayErrorCodes.GatewayUnavailable, true, message, null, null, innerException);

/// <summary>A management operation without its permission. The message says nothing of the resource.</summary>
public sealed class GatewayForbiddenException(string permission)
    : ModelException(GatewayErrorCodes.Forbidden, false, $"The caller lacks the permission '{permission}'.")
{
    /// <summary>The permission that was missing.</summary>
    public string Permission { get; } = permission;
}

/// <summary>Invalid configuration, found at start-up or when settings are written. Names the key, the value found and the fix.</summary>
public sealed class GatewayConfigurationException : ModelException
{
    /// <summary>Creates the exception with one error.</summary>
    /// <param name="message">The error, with the key and the fix.</param>
    /// <param name="code">The code: <c>gateway.configuration</c> unless a narrower one applies.</param>
    public GatewayConfigurationException(string message, string code = GatewayErrorCodes.Configuration)
        : base(code, false, message) => Errors = [message];

    /// <summary>Creates the exception with every error found.</summary>
    /// <param name="errors">The errors.</param>
    public GatewayConfigurationException(IReadOnlyList<string> errors)
        : base(GatewayErrorCodes.Configuration, false,
            $"The Prism Gateway configuration is invalid ({errors.Count} error{(errors.Count == 1 ? "" : "s")}):{Environment.NewLine}- " + string.Join(Environment.NewLine + "- ", errors)) =>
        Errors = errors;

    /// <summary>Every error, each with the key and the fix.</summary>
    public IReadOnlyList<string> Errors { get; }
}
