using System.Collections;
using System.Diagnostics;

namespace Prism.Gateway.Diagnostics;

/// <summary>The state of the log scope of a call: structured pairs, named as the suite's attributes are, and a short text. Never a credential, a prompt
/// or a response (design 07, section 4).</summary>
internal sealed class CallLogScope : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly List<KeyValuePair<string, object?>> _pairs;

    public CallLogScope(string tenant, string connection, string model, ModelUse use)
    {
        _pairs =
        [
            new(GatewayTelemetryNames.TenantId, tenant),
            new(GatewayTelemetryNames.Connection, connection),
            new("gen_ai.request.model", model),
            new(GatewayTelemetryNames.Feature, use.Feature),
        ];
        if (use.Tags.RunId is { } run)
        {
            _pairs.Add(new(GatewayTelemetryNames.RunId, run));
        }

        if (use.Tags.SessionId is { } session)
        {
            _pairs.Add(new(GatewayTelemetryNames.SessionId, session));
        }

        if (Activity.Current is { } activity)
        {
            _pairs.Add(new("trace_id", activity.TraceId.ToHexString()));
            _pairs.Add(new("span_id", activity.SpanId.ToHexString()));
        }
    }

    public int Count => _pairs.Count;

    public KeyValuePair<string, object?> this[int index] => _pairs[index];

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _pairs.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => string.Join(", ", _pairs.Select(p => $"{p.Key}={p.Value}"));
}
