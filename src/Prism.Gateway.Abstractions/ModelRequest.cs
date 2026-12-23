using Microsoft.Extensions.AI;

namespace Prism.Gateway;

/// <summary>The one service through which a consumer obtains a model (design 01, section 4).</summary>
public interface IModelGateway
{
    /// <summary>Resolves the request to a chat client. Refusals are thrown here, before any provider is called.</summary>
    /// <param name="request">Who asks, for what and with which policy.</param>
    /// <param name="ct">Cancels the resolution.</param>
    /// <returns>A thin client for this request over cached parts.</returns>
    ValueTask<IChatClient> GetChatClientAsync(ModelRequest request, CancellationToken ct);

    /// <summary>Resolves the request to an embedding generator.</summary>
    /// <param name="request">Who asks, for what and with which policy. Fallbacks are not allowed.</param>
    /// <param name="ct">Cancels the resolution.</param>
    /// <returns>A thin generator for this request over cached parts.</returns>
    ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRequest request, CancellationToken ct);

    /// <summary>Resolves the request to a reranker.</summary>
    /// <param name="request">Who asks, for what and with which policy. Fallbacks are not allowed.</param>
    /// <param name="ct">Cancels the resolution.</param>
    /// <returns>A thin reranker for this request over cached parts.</returns>
    ValueTask<IReranker> GetRerankerAsync(ModelRequest request, CancellationToken ct);
}

/// <summary>A request for a model: the tenant, the target, the use and the policy of the call.</summary>
public sealed record ModelRequest
{
    /// <summary>The tenant identifier of the suite contract. Required and never empty.</summary>
    public required string Tenant { get; init; }

    /// <summary>A model, a route, or the default of a kind.</summary>
    public required ModelTarget Target { get; init; }

    /// <summary>What the call serves: the feature, the lane and the tags.</summary>
    public required ModelUse Use { get; init; }

    /// <summary>Models tried in order after the target (GW-API-10).</summary>
    public IReadOnlyList<ModelRef> Fallbacks { get; init; } = [];

    /// <summary>Capabilities every model of the route must declare (GW-CAT-4).</summary>
    public ModelCapabilities Requires { get; init; }

    /// <summary>No retry, wait or fallback goes beyond this instant (GW-API-8).</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>A request for the default tenant of a single-tenant host.</summary>
    /// <param name="model">A model reference, <c>connection/model</c>.</param>
    /// <param name="feature">What the call serves.</param>
    /// <returns>A request with the tenant <see cref="GatewayTenants.Default"/>.</returns>
    public static ModelRequest For(string model, string feature) =>
        For(ModelRef.Parse(model), new ModelUse(feature));

    /// <summary>A request for the default tenant of a single-tenant host.</summary>
    /// <param name="target">The target of the request.</param>
    /// <param name="use">What the call serves.</param>
    /// <returns>A request with the tenant <see cref="GatewayTenants.Default"/>.</returns>
    public static ModelRequest For(ModelTarget target, ModelUse use) =>
        new() { Tenant = GatewayTenants.Default, Target = target, Use = use };
}

/// <summary>A reference to a model on a connection. Its text form is <c>connection/model</c>.</summary>
/// <param name="Connection">The connection's name.</param>
/// <param name="Model">The provider's name for the model.</param>
public readonly record struct ModelRef(string Connection, string Model)
{
    /// <summary>Reads <c>connection/model</c>. The model part may itself contain slashes.</summary>
    /// <param name="text">The text form.</param>
    /// <returns>The reference.</returns>
    /// <exception cref="FormatException">The text has no slash, or an empty part; the message gives the reason.</exception>
    public static ModelRef Parse(string text)
    {
        if (!TryParse(text, out var reference, out var reason))
        {
            throw new FormatException($"'{text}' is not a model reference: {reason}. Write it as 'connection/model'.");
        }

        return reference;
    }

    /// <summary>Reads <c>connection/model</c> without throwing.</summary>
    /// <param name="text">The text form.</param>
    /// <param name="reference">The reference, when the text is valid.</param>
    /// <returns>Whether the text is a model reference.</returns>
    public static bool TryParse(string? text, out ModelRef reference) => TryParse(text, out reference, out _);

    private static bool TryParse(string? text, out ModelRef reference, out string reason)
    {
        reference = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            reason = "it is empty";
            return false;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            reason = "it has no slash";
            return false;
        }

        var connection = text[..slash];
        var model = text[(slash + 1)..];
        if (connection.Length == 0)
        {
            reason = "the connection part is empty";
            return false;
        }

        if (model.Length == 0)
        {
            reason = "the model part is empty";
            return false;
        }

        reference = new ModelRef(connection, model);
        reason = string.Empty;
        return true;
    }

    /// <summary>The text form, <c>connection/model</c>.</summary>
    /// <returns>The text form.</returns>
    public override string ToString() => $"{Connection}/{Model}";
}

/// <summary>What a request asks for: a model, a route, or the default of a kind.</summary>
public abstract record ModelTarget
{
    private protected ModelTarget()
    {
    }

    /// <summary>One model.</summary>
    /// <param name="Reference">The model.</param>
    public sealed record Model(ModelRef Reference) : ModelTarget
    {
        /// <inheritdoc />
        public override string ToString() => Reference.ToString();
    }

    /// <summary>A named route.</summary>
    /// <param name="Name">The route's name.</param>
    public sealed record Route(string Name) : ModelTarget
    {
        /// <inheritdoc />
        public override string ToString() => $"route:{Name}";
    }

    /// <summary>The default model of a kind.</summary>
    /// <param name="Kind">The kind.</param>
    public sealed record Default(ModelKind Kind) : ModelTarget
    {
        /// <inheritdoc />
        public override string ToString() => $"default:{Kind}";
    }

    /// <summary>A model reference is a target of one model.</summary>
    /// <param name="reference">The model.</param>
    public static implicit operator ModelTarget(ModelRef reference) => new Model(reference);

    /// <summary>A target of one model.</summary>
    /// <param name="reference">The model.</param>
    /// <returns>The target.</returns>
    public static ModelTarget FromModelRef(ModelRef reference) => new Model(reference);
}

/// <summary>What a call serves.</summary>
/// <param name="Feature">The feature, such as <c>agents.run</c> or <c>rag.ingest.embed</c>. Required.</param>
public sealed record ModelUse(string Feature)
{
    /// <summary>Interactive by default (GW-API-3).</summary>
    public ModelLane Lane { get; init; } = ModelLane.Interactive;

    /// <summary>The caller's tags, which reach the usage record and the span.</summary>
    public ModelCallTags Tags { get; init; } = ModelCallTags.None;
}

/// <summary>The lane of a call, for rate limiting.</summary>
public enum ModelLane
{
    /// <summary>A user waits; a long wait for a rate limit is refused.</summary>
    Interactive,

    /// <summary>A bulk job; it waits for a rate limit within its deadline.</summary>
    Background,
}

/// <summary>The kind of a model.</summary>
public enum ModelKind
{
    /// <summary>A chat model, an <see cref="IChatClient"/>.</summary>
    Chat,

    /// <summary>An embedding model.</summary>
    Embedding,

    /// <summary>A reranking model.</summary>
    Rerank,
}

/// <summary>Identifiers that travel with a call to its usage record and span. Values are identifiers, never content.</summary>
public sealed record ModelCallTags
{
    /// <summary>The largest length of a tag's value.</summary>
    public const int MaxValueLength = 128;

    /// <summary>The largest number of extra tags.</summary>
    public const int MaxExtraEntries = 16;

    /// <summary>The largest length of an extra tag's key.</summary>
    public const int MaxExtraKeyLength = 64;

    /// <summary>No tags. One shared instance.</summary>
    public static ModelCallTags None { get; } = new();

    /// <summary>The run, in Prism-Agents.</summary>
    public string? RunId { get; init; }

    /// <summary>The session.</summary>
    public string? SessionId { get; init; }

    /// <summary>The user for whom the call is made.</summary>
    public string? UserId { get; init; }

    /// <summary>The agent.</summary>
    public string? Agent { get; init; }

    /// <summary>The step of a run.</summary>
    public int? Step { get; init; }

    /// <summary>A resource the call concerns.</summary>
    public string? ResourceId { get; init; }

    /// <summary>Further identifiers. Not written to spans or metrics.</summary>
    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();

    /// <summary>Checks the limits of design 04, section 2.</summary>
    /// <returns>The first violation, or null.</returns>
    public string? Validate()
    {
        foreach (var (name, value) in new[] { ("RunId", RunId), ("SessionId", SessionId), ("UserId", UserId), ("Agent", Agent), ("ResourceId", ResourceId) })
        {
            if (value is { Length: > MaxValueLength })
            {
                return $"the tag {name} is longer than {MaxValueLength} characters";
            }
        }

        if (Extra.Count > MaxExtraEntries)
        {
            return $"more than {MaxExtraEntries} extra tags";
        }

        foreach (var (key, value) in Extra)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaxExtraKeyLength)
            {
                return $"an extra tag key is empty or longer than {MaxExtraKeyLength} characters";
            }

            if (value is null || value.Length > MaxValueLength)
            {
                return $"the extra tag '{key}' is longer than {MaxValueLength} characters";
            }
        }

        return null;
    }
}

/// <summary>The rules for tenant identifiers (design 06, section 1).</summary>
public static class GatewayTenants
{
    /// <summary>The tenant of a single-tenant host.</summary>
    public const string Default = "default";

    /// <summary>The audit trail's name for what belongs to no tenant.</summary>
    public const string System = "$system";

    /// <summary>The largest length of a tenant identifier.</summary>
    public const int MaxLength = 128;

    /// <summary>Checks a tenant identifier: letters, digits, hyphen, underscore and dot, at most 128 characters, compared exactly.</summary>
    /// <param name="tenant">The identifier.</param>
    /// <param name="parameterName">The parameter to name in the exception.</param>
    /// <exception cref="ArgumentException">The identifier is empty or malformed.</exception>
    public static void Validate(string? tenant, string parameterName = "tenant")
    {
        var reason = Check(tenant);
        if (reason is not null)
        {
            throw new ArgumentException($"The tenant is {reason}. A request and every store operation name one tenant (GW-TEN-1).", parameterName);
        }
    }

    /// <summary>Checks a tenant identifier without throwing.</summary>
    /// <param name="tenant">The identifier.</param>
    /// <returns>Null when valid, otherwise why it is not.</returns>
    public static string? Check(string? tenant)
    {
        if (string.IsNullOrEmpty(tenant))
        {
            return "empty";
        }

        if (tenant.Length > MaxLength)
        {
            return $"longer than {MaxLength} characters";
        }

        if (tenant[0] == '$')
        {
            return "reserved: an identifier that starts with '$' belongs to the gateway";
        }

        foreach (var c in tenant)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                return "malformed: only letters, digits, '-', '_' and '.' are allowed";
            }
        }

        return null;
    }
}
