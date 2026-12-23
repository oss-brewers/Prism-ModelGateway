# Observability

Requirements: section 7.10, `GW-OBS-*`. Design 07.

The gateway emits through the .NET diagnostics types only: the `ActivitySource` and the `Meter`, both named `Prism.Gateway`, and `ILogger`. It references no exporter. You add it to your own OpenTelemetry set-up:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(GatewayTelemetryNames.SourceName))
    .WithMetrics(m => m.AddMeter(GatewayTelemetryNames.SourceName))
    .UseOtlpExporter();
```

There is no `AddPrismGatewayInstrumentation()`: `AddSource` and `AddMeter` are enough. The gateway creates Microsoft.Extensions.AI's telemetry clients under the same name, so the spans of attempts and the `gen_ai.client.*` metrics come through `Prism.Gateway` too.

## Spans

| Span | One for |
|---|---|
| `prism.gateway.call` | A request, across retries and fallbacks. A refused call has one too, with `error.type` and no attempt |
| `chat <model>`, `embeddings <model>` | An attempt (Microsoft.Extensions.AI's `gen_ai` conventions) |
| `rerank <model>` | A rerank request |

The call span carries:

- **Attributes:** tenant (`prism.tenant.id`), feature, lane, connection, route, attempts and outcome.
- **Events:** each retry, fallback and rate-limit wait.

The caller's other tags are added under `prism.gateway.tag.`. Content is never on a span unless both the operator and the tenant consented; see [security](security.md#content).

## Metrics

The instruments, their units and dimensions are in [telemetry](../reference/telemetry.md). The ones to alert on:

| Instrument | Alert when |
|---|---|
| `prism.gateway.usage.dropped` | Above zero: usage is under-reported |
| `prism.gateway.quota.warnings` | A tenant reached 80 % of a quota |
| `prism.gateway.quota.refusals`, `prism.gateway.ratelimit.refusals` | Rising: tenants are being refused |
| `prism.gateway.model.errors` by `error.type` | `model.auth_failed` above zero; `model.unavailable` rising |
| `prism.gateway.call.overhead` | p99 above a few milliseconds: the gateway itself is slow |

The tenant is a metric dimension only when `Telemetry:MetricsByTenant` is true, because tenants can be many. Run, session and user are never dimensions.

## Logs

Log event ids are stable, from 1001 to 5002. They are listed in [telemetry](../reference/telemetry.md#log-events). The rules:

- Records written during a call carry a scope with the tenant, connection, model and feature, and the run and session where the request has them. The scope is opened for each model, so a fallback logs under the model it called.
- A failed call is logged once, at `Warning`, with its code and the provider's request id.
- No log record holds a credential, a prompt or a response.
- Audit records are logged under the category `Prism.Gateway.Audit` when no audit sink is registered.

## Health checks

```csharp
builder.Services.AddHealthChecks()
    .AddPrismGatewayStore()                       // tag "ready"
    .AddPrismGatewayConnection("openai");         // optional; cached for 60 s
```

[Operations](../operations.md#health-statuses) says what each status means.
