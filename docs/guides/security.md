# Security

Requirements: sections 7.8 and 9, `GW-SEC-*`. Design 06 §5–§13. To report a vulnerability, see [SECURITY.md](../../SECURITY.md).

## What the host supplies

The gateway takes its security decisions through interfaces that the host implements. A default that is safe is registered for each:

| Interface | Register with | Default | Asked |
|---|---|---|---|
| `IGatewayAuthorizer` | `UseAuthorizer<T>()` | Grants nothing | Before every management operation |
| `IEndpointGuard` | `UseEndpointGuard<T>()` | `DenyTenantEndpointsGuard`: refuses every tenant endpoint | When a tenant's endpoint is written, when its client is built, and for each resolved address when a connection opens |
| `ISecretProvider` | `UseSecretProvider<T>()` | `ConfigurationSecretProvider` | When a client is built |
| `IGatewayAuditSink` | `UseAuditSink<T>()` | A log record under `Prism.Gateway.Audit` | After every management change, and on refusals |
| `IRedactor` | `UseRedactor<T>()` | None | On outbound text with `Redaction:Outbound`, and on content captured for telemetry |

`AuthorizeAllForDevelopment()` grants every permission. The host refuses to start with it outside the Development environment.

## Authorisation

`IModelGateway` and `IModelCatalogue` take no caller: they are for a product's own code, which has already decided who may do what.

Management operations take a `ClaimsPrincipal` first: `IGatewayAdministration` and `IUsageReader`. Each asks the authoriser for a named permission. Refusals:

- A refusal throws `GatewayForbiddenException` (`gateway.forbidden`) and is audited.
- A refusal says nothing about whether the tenant or the resource exists.
- An authoriser that throws, or does not answer in 2 s, refuses.

[Permissions and audit](../reference/permissions-and-audit.md) lists the permissions, the operation that needs each, and the audit actions.

## The endpoint guard

A tenant's endpoint could point at the deployment's own network or at a cloud metadata address. By default every tenant endpoint is refused. A host that lets tenants name their own endpoints registers a guard that allows only what it means to allow.

The gateway ships a reference guard, `PublicEndpointGuard`, for the common case. It allows an endpoint only when all of these hold:

- the scheme is `https`, with no user name or password in the address;
- the port is 443, or one of the ports the host names;
- the host is not a local name such as `localhost`, `*.local`, `*.internal` or a name without a dot;
- every address the name resolves to, checked when the connection opens, is a public unicast address.

It refuses private, loopback, shared (100.64.0.0/10), link-local including 169.254.169.254, unique-local, multicast, reserved and documentation ranges. It also refuses the IPv6 forms that carry an IPv4 address: IPv4-mapped, NAT64, 6to4 and Teredo.

```csharp
builder.Services.AddPrismGateway(builder.Configuration).UseEndpointGuard<PublicEndpointGuard>();

// Other ports:
builder.Services.AddSingleton<IEndpointGuard>(new PublicEndpointGuard([443, 8443]));
```

For a narrower rule, such as a fixed list of host names, write your own `IEndpointGuard`. `PublicEndpointGuard.IsPublic(address)` is public, so your guard can reuse the address rule.

The gateway does its part:

- **It connects to the address it checked.** The name is resolved once, the address is checked, and that address is used. A DNS answer that changes in between is not followed.
- **No redirects.** A client follows no redirect.
- **Fail closed.** A guard that throws or takes longer than 2 s blocks the endpoint (`endpoint.blocked`).
- **The operator's endpoints are not guarded.** Endpoints in the deployment's configuration and the providers' defaults are trusted.

## Transport

- **TLS.** Every endpoint is `https` with certificate validation. No option turns validation off.
- **Plain HTTP** is allowed only for a connection that says `AllowInsecureTransport`. For a tenant's connection, the deployment must allow it as well.
- **PostgreSQL** requires `SSL Mode=VerifyFull` unless `Stores:PostgreSql:AllowInsecureTransport` is set.

## Content

The gateway passes content through: it does not store, inspect or rewrite it, apart from optional outbound redaction.

- **Telemetry.** Content reaches telemetry only when both the operator (`Telemetry:CaptureContent`) and the tenant (`CaptureContent` in its settings) consent, and only through the redactor if one is registered. One tenant's consent never opens another's.
- **Outbound redaction.** With `Redaction:Outbound`, outbound text is rewritten through the redactor before it is sent. A redactor that throws, or takes longer than `Redaction:Timeout` (2 s), fails the call (`gateway.unavailable`), and the text is not sent.
- **Instructions in content.** The gateway executes nothing in a response and invokes no tools. Nothing in a response can change the tenant, credential, route or limits of a call.

## Failing closed, and egress

When a check cannot be evaluated, the call or operation is refused. [Inventories](../reference/inventories.md) lists:

- Every check, with its refusal and its timeout.
- Every network call, with its timeout.
- Everything that leaves the deployment.

The gateway sends nothing to its authors: no telemetry of its own, no update check, no download at run time.

## The threat model

Design 06 §13 lists threats T1–T17 and their mitigations. The review of each against the built component is kept in `build/release/records/`.
