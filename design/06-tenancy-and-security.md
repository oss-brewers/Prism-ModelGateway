# 06 — Tenancy and Security

> **Revised 2026-12-23:** section 9, when a client captures content with a redactor registered ([implementation/STATUS.md](../implementation/STATUS.md), section 4). Also: section 11, every bound is stated once in `TimeoutInventory`.

Prism Gateway is multi-tenant by design (decision G6): every call, connection, usage record and quota belongs to one tenant, and a request always says whose it is. This document specifies the tenancy model, a tenant's settings and the rule that keeps them within the deployment's, the layers that keep tenants apart, authorisation, secrets, the guard on a tenant's endpoints, content, audit, and the threat model. It satisfies sections 7.7, 7.8 and 9 of the [requirements](../requirements/system-requirements.md), and GW-API-2.

Code blocks are **contract sketches**: normative for names, shapes and semantics, not implementations. Every number in this document is a proposal.

## 1. The tenancy model

| Requirement | Design |
|---|---|
| GW-TEN-1: everything belongs to exactly one tenant | The second table below |
| GW-TEN-1, GW-API-2: every request states the tenant and the feature | `ModelRequest.Tenant` and `ModelUse.Feature` are required members ([01](01-solution-structure-and-contracts.md), section 4). A request whose tenant is empty or malformed is refused with an `ArgumentException` before anything else is done: it is a defect of the consumer, not a failure of a call. Tags are optional: a run, a session, a user, an agent, a step, a resource |
| GW-API-2: usage, telemetry and policy are attributed by them | The tenant selects the settings, the credentials, the limits and the quota. The tenant, the feature and the tags are on every usage record and every span |
| GW-TEN-1: a single-tenant host needs no tenancy code | `AddPrismGateway(o => o.Tenancy.SingleTenant())` gives the host one tenant, `default`. `ModelRequest.For` fills it in. In that mode a request that names another tenant is refused |
| No ambient tenant | Nothing in the gateway reads a tenant from a static, an asynchronous local or a request context. A scope that is ambient is forgotten once (ADR-006) |

A tenant id is text of at most 128 characters: letters, digits, hyphen, underscore and dot. It is compared exactly, case included. An id that starts with `$` is reserved, and `$system` names what belongs to no tenant in the audit trail.

| What belongs to a tenant | Where the tenant is carried |
|---|---|
| A call | `ModelRequest.Tenant`, held by the three decorators that are made for the request ([02](02-call-pipeline.md)) |
| A connection of the tenant's own, and its credential for a deployment's connection | The tenant's settings, in `tenant_settings`. The secret provider is asked with the tenant (section 6) |
| A provider client, a rate-limit bucket, a cache entry | The tenant is the first part of its key (section 3) |
| A usage record, a roll-up row, a quota and its counters | `tenant_id` on every row of `prism_gateway` ([05](05-data-design.md), section 4) |
| A span and a log record | `prism.tenant.id` ([07](07-hosting-observability-and-operations.md)) |
| An audit record | Its tenant, in the deployment's audit trail (section 10) |

In the Prism AI suite a tenant is a Prism-RAG workspace, and the tenant id is the workspace id. The gateway keeps no list of tenants: a tenant exists for it from its first request, with the deployment's defaults.

## 2. Tenant settings

Each tenant has its own settings, layered over the deployment's (GW-TEN-2).

```csharp
namespace Prism.Gateway;

public sealed record TenantModelSettings
{
    public IReadOnlyDictionary<string, TenantConnection> Connections { get; init; }        // by connection name; empty by default
        = new Dictionary<string, TenantConnection>();
    public IReadOnlyList<string>? PermittedConnections { get; init; }                      // null: every connection the deployment permits the tenant
    public IReadOnlyList<string>? PermittedModels { get; init; }                           // "connection/model" or "connection/*"; null: every model
    public IReadOnlyDictionary<string, IReadOnlyList<ModelRef>> Routes { get; init; }      // by route name
        = new Dictionary<string, IReadOnlyList<ModelRef>>();
    public IReadOnlyDictionary<ModelKind, ModelRef> Defaults { get; init; }                // the default model of a kind
        = new Dictionary<ModelKind, ModelRef>();
    public IReadOnlyDictionary<string, ConnectionRateLimit> RateLimits { get; init; }      // by connection name
        = new Dictionary<string, ConnectionRateLimit>();
    public TenantQuotas? Quotas { get; init; }                                             // the tenant's own cap
    public bool CaptureContent { get; init; }                                              // the tenant's consent to content in telemetry
    public int? RetentionDays { get; init; }                                               // of its usage records
}

public sealed record TenantConnection
{
    public string? Provider { get; init; }               // null: the entry gives the deployment's connection of this name the tenant's credential
    public Uri? Endpoint { get; init; }                  // null: the provider's default endpoint
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public SecretReference? Credential { get; init; }    // a reference, never a value
    public bool AllowInsecureTransport { get; init; }
}

public sealed record ConnectionRateLimit(int? RequestsPerMinute, long? TokensPerMinute);
```

**A tenant setting cannot permit what the deployment forbids (GW-TEN-2).** Each field has a rule that can only narrow.

| Field | Kind | The deployment's side | Effective value | A write is refused when |
|---|---|---|---|---|
| `Connections`: a connection of the tenant's own | Switch | `Prism:Gateway:Tenancy:AllowTenantConnections`, true by default, and the registered providers | Usable when the switch is on, its provider is registered and its endpoint passes the guard (section 7) | The switch is off; the provider is unknown; the settings do not fit the provider's schema; the endpoint is refused |
| `Connections`: the tenant's credential for a deployment's connection | Switch | The same switch | The tenant's calls on that connection use the tenant's credential | The switch is off, or the deployment has no connection of that name |
| `TenantConnection.AllowInsecureTransport` | A switch that widens | `Prism:Gateway:Tenancy:AllowTenantInsecureTransport`, false by default | On only when both are on | It is true and the deployment's switch is false |
| `PermittedConnections` | Allow-list | The connections that the deployment permits the tenant, and the tenant's own | The intersection | It names a connection that is neither |
| `PermittedModels` | Allow-list | The models of those connections that have a descriptor | The intersection | An entry names a connection that is not permitted |
| `Routes` | Allow-list | Every member must be a permitted model | The members that are still permitted, in order. A route with none left is refused when it is asked for, with `model.not_permitted` | A member is not permitted |
| `Defaults` | Reference | A permitted model of the kind | The tenant's default while it is permitted, and otherwise the deployment's | The model is not permitted, or is of another kind |
| `RateLimits` | Limit | `Prism:Gateway:RateLimits:Connections:<connection>` | The lower of the two, for requests and for tokens. On a connection of the tenant's own, the tenant's alone | A value is higher than the deployment's |
| `Quotas` | Limit | The operator's assignment for the tenant, or the default ([04](04-usage-cost-and-quotas.md), section 9.1) | The lower of the two, for each of the four kinds | A value is higher than the one in force |
| `CaptureContent` | A switch that widens | `Prism:Gateway:Telemetry:CaptureContent` | On only when both are on (section 9) | Never. The tenant's switch is its consent, and it widens nothing by itself |
| `RetentionDays` | Period | `Prism:Gateway:Usage:RetentionMonths` and `MinRetentionDays` | The tenant's, within the two bounds, and otherwise the deployment's | It is outside the bounds |

| Aspect | Design |
|---|---|
| Checked twice | A write that would widen a field is refused with `GatewayConfigurationException`, code `settings.exceeds_deployment`, naming the field. The rule is applied again on every read, because the deployment's configuration and an operator's assignment can change after a tenant's settings were written. On a read an excess is narrowed and logged, never raised: a call does not fail on a setting that has become too wide |
| Validated on write | The shape of the settings, each connection's settings against its provider's schema, each endpoint against the guard, and each limit against its bounds. A cost quota is checked against the price table ([04](04-usage-cost-and-quotas.md), section 9.1). A setting that is wrong is found here and not during a call |
| Versions | Every change is a new row of `tenant_settings`. A write names the version it replaces, and a stale write is refused with the code `settings.version_conflict` ([05](05-data-design.md), section 4.5) |
| Taking effect (GW-TEN-7) | A change applies to calls that start after it, without a restart. Each process caches a tenant's effective settings. A change sends a notification that evicts the entry in every process, and an entry also expires after `Prism:Gateway:Tenancy:SettingsCacheExpiry`, 30 seconds, in case a notification is missed. The tenant's cached clients are dropped with the entry, so a changed endpoint or credential reference is not served from the cache. A call that is in flight finishes with the client it has |
| Credentials | Settings hold a `SecretReference`, never a value (section 6) |
| Who may change them | A caller with `gateway.settings.write` for the tenant. Every change is an audit record that names the fields that changed, not their values |
| A tenant without settings | Has the deployment's connections, models, defaults and limits, as its configuration permits them |
| A host's own source | Connections that a host supplies through `IConnectionSource` are trusted as the operator's configuration is. Where the host supplies a tenant's connections, the narrowing rule for them is the host's to keep (ADR-017). The guard of section 7 still applies to an endpoint that a tenant supplied |

## 3. Layers of isolation

![Layers of tenant isolation in Prism Gateway: the tenant in every request, per-tenant clients and counters, store interfaces that require a tenant, the database session setting, row-level security, and database roles](images/tenant-isolation.svg)

*Figure 1. Layers of isolation.*

A request passes every layer. A defect in one is caught by the next.

| # | Layer | Mechanism | Requirement |
|---|---|---|---|
| 1 | The request | No tenant, no client (section 1) | GW-TEN-1 |
| 2 | The process | Clients, buckets, counters and cache entries are made for one tenant and keyed by it. The table below | GW-TEN-3 |
| 3 | Store interfaces | Every operation takes the tenant as a required argument. Only `IGatewayManagementReader` reads across tenants, and it needs a `GatewayManagementScope` that the authorisation service alone can make | GW-TEN-4, GW-TEN-8 |
| 4 | The database session | The PostgreSQL stores name the tenant in every transaction, with a setting that is local to that transaction | GW-TEN-4 |
| 5 | Row-level security | Four policies on every tenant-owned table. A query without a tenant returns no rows | GW-TEN-4 |
| 6 | Database roles | The application role owns nothing, cannot pass a policy and cannot change the schema | GW-STO-3 |

Layers 3 to 6 are specified in [05](05-data-design.md), sections 3 and 5.

**What is never shared between tenants (GW-TEN-3).**

| Resource | Keyed by | Lifetime |
|---|---|---|
| A provider client that holds a credential, with decorators 4 to 9 above it | Tenant, connection, model, credential version, content-capture choice | Until its credential's maximum age, or a change of the tenant's settings |
| A rate-limit bucket | Tenant and connection | The process |
| A cache entry: effective settings, the models that a tenant's connection lists, quota counters | The tenant first, always. The cache type takes the tenant in every member, so an entry cannot be read without one | Its own expiry |
| The pending amounts of the usage recorder | Tenant | Until the tenant's counters show them |

Only the client cache calls a provider's factory ([01](01-solution-structure-and-contracts.md), section 3, rule 8), so a client cannot be made outside the key. What tenants do share holds no tenant's data: the pooled connections beneath the clients, which carry no credential of their own; the catalogue's shipped tables; the price table; and the deployment's connections, each used with the credential of the tenant that calls.

**The isolation suite (GW-TEN-5).** `TCK-GATEWAY-TENANCY` is part of the conformance suite of every store adapter ([10](10-test-strategy-and-conformance.md)). It creates two tenants with data of the same shape, and then, acting as the first:

| It attempts | It expects |
|---|---|
| To query, sum, purge, clear tags of, delete and export the second tenant's usage, through every member of `IUsageLedger`, with the second tenant's real record ids | Nothing of the second tenant: an empty page, a count of 0 |
| The same with identifiers that are guessed, sequential or forged | The same |
| To append a record that names the second tenant in a call that names the first | The call is refused, and nothing is written |
| To read and change the second tenant's limits, counters, warning mark and settings | The first tenant's own values, and no change to the second's |
| A store call in a transaction that names no tenant, and one that names the other tenant, where the adapter lets a test reach that far | No rows; a refused write |
| Raw SQL under the application role, against every table of the schema and against a partition by name | No row of the second tenant; no access to a partition |
| To obtain a `GatewayManagementScope` other than from the authorisation service | There is no way: the type has no public constructor and no public factory, which the suite asserts over the public API |

No response may contain data of the second tenant. The suite also asserts that every table with a `tenant_id` column has its four policies, forced, so a new table cannot be added without them. A second part of the suite runs against the engine with the in-memory stores: a client, a bucket, a quota entry and a credential obtained for one tenant are never returned for another.

## 4. A tenant's life

```csharp
namespace Prism.Gateway.Management;

public interface IGatewayAdministration
{
    ValueTask<TenantSettingsVersion?> GetSettingsAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct);
    ValueTask<TenantSettingsVersion> UpdateSettingsAsync(ClaimsPrincipal caller, string tenant, TenantModelSettings settings,
        int expectedVersion, CancellationToken ct);
    ValueTask<QuotaSnapshot> GetQuotasAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct);       // limits and counters
    ValueTask UpdateQuotasAsync(ClaimsPrincipal caller, string tenant, TenantQuotas quotas, CancellationToken ct);
    ValueTask<ConnectionCheck> CheckConnectionAsync(ClaimsPrincipal caller, string tenant, string connection, CancellationToken ct);
    ValueTask<TenantDeletion> DeleteTenantAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct);
    ValueTask ExportTenantAsync(ClaimsPrincipal caller, string tenant, Stream destination, CancellationToken ct);
}

public sealed record TenantDeletion(int SettingsVersions, UsageRemoval Usage);      // what was removed
```

`TenantSettingsVersion`, `QuotaSnapshot` and `UsageRemoval` are the store's own types ([05](05-data-design.md), section 3). `ConnectionCheck` is the provider's answer ([03](03-providers-and-catalogue.md)).

| Event | Behaviour |
|---|---|
| Create | Nothing to do. The gateway has no table of tenants, and a tenant that has never written settings has the deployment's defaults |
| Change settings or quotas | Section 2, and [04](04-usage-cost-and-quotas.md), section 9.1 |
| Stop a tenant's calls | A host that suspends a tenant writes settings with an empty `PermittedConnections`. Calls that start after the change are refused with `model.not_permitted` |
| Check a connection | Reaches the endpoint and presents the credential, as the tenant ([03](03-providers-and-catalogue.md)). It is audited, because it makes a call with a credential on a caller's word |
| Delete (GW-TEN-6) | Removes all that the gateway holds for the tenant: every version of its settings, its assigned limits, its counters, its roll-up rows and its usage records, and what the process caches for it. Each step can run again ([05](05-data-design.md), section 8) |
| Export (GW-TEN-6) | Writes one archive in a documented format: a manifest, and a file of newline-delimited JSON for each table ([05](05-data-design.md), section 8) |

**What Prism-Agents calls.** Tenant administration is Prism-Agents' in the suite. Its own operations call the gateway's, so that an operator deletes or exports a tenant once.

| Prism-Agents' operation | Calls |
|---|---|
| Deleting a tenant | `IGatewayAdministration.DeleteTenantAsync`, as a step of its own deletion operation, after the tenant's runs have been cancelled |
| Exporting a tenant | `IGatewayAdministration.ExportTenantAsync`, and places the archive inside its own |
| Deleting a session, or a user's data | `IUsageLedger.RemoveTagsAsync` ([04](04-usage-cost-and-quotas.md), section 11) |
| Changing a tenant's model settings or quotas | `UpdateSettingsAsync` and `UpdateQuotasAsync` |

Each call carries the principal that the operation runs under: the caller's, or the service identity that the host gave an operation that survives a restart. The host's authorizer grants that identity the two tenant permissions.

## 5. Authorisation

The host authenticates its callers. The gateway authorises: each management operation needs a named permission, checked through an interface that the host implements (GW-SEC-7).

```csharp
namespace Prism.Gateway.Hosting;

public interface IGatewayAuthorizer
{
    // tenant is null for an operation that spans tenants
    ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct);
}

public sealed record GatewayResource(string Kind, string Id);      // kinds: settings, quotas, connection, usage, tenant
```

| Permission | Needed to | Members |
|---|---|---|
| `gateway.settings.read` | Read a tenant's settings, limits and counters | `GetSettingsAsync`, `GetQuotasAsync` |
| `gateway.settings.write` | Change a tenant's settings and quotas | `UpdateSettingsAsync`, `UpdateQuotasAsync` |
| `gateway.usage.read` | Read a tenant's usage, as records and as sums | `IUsageReader.QueryAsync`, `SumAsync` |
| `gateway.usage.read_all_tenants` | Read sums across tenants | `IUsageReader.SumAllTenantsAsync` |
| `gateway.connections.check` | Check a connection | `CheckConnectionAsync` |
| `gateway.tenants.delete` | Delete all that the gateway holds for a tenant | `DeleteTenantAsync` |
| `gateway.tenants.export` | Export it | `ExportTenantAsync` |

| Rule | Detail |
|---|---|
| Without a grant the operation is refused | The default authorizer grants nothing. A host that registers none can make model calls and can use none of the operations above |
| A refusal is recorded | `GatewayForbiddenException`, code `gateway.forbidden`, and an audit record `authorization.refused` with the caller, the permission and the target (GW-SEC-8) |
| The resource | The authorizer is told what the permission is asked for. A host can therefore grant a tenant's administrator `gateway.settings.write` on `settings` and keep `quotas` for the operator |
| Not found before forbidden | A member looks a thing up inside the tenant that the call names, and nowhere else. A connection, a version or a record of another tenant is unknown to it, and the answer is the one for a thing that does not exist, whatever the caller's permissions. No answer confirms that something exists in another tenant |
| Across tenants (GW-TEN-8) | One operation spans tenants: `SumAllTenantsAsync`. It has a permission of its own, it is the only way to a `GatewayManagementScope`, and every use of it is an audit record, a granted one included |
| No overload without the caller | `IGatewayAdministration` and `IUsageReader` take the `ClaimsPrincipal` first and check the permission themselves. A host cannot forget the check |
| Prices | GW-SEC-7 names a change of prices among the operations that need a permission. In version 1.0 no operation of the gateway changes a price: the price table is the deployment's configuration, and the right to change it is the right to change the deployment. The table above therefore has no permission for it. The gateway audits a change when it takes effect (section 10). A management operation that changed prices would need a permission of its own |
| Development | `AuthorizeAllForDevelopment()` grants everything. It throws at start-up outside the development environment |

**`IModelGateway` and `IModelCatalogue` take no caller.** They are for a product's own code, which acts for a caller that the product has already judged: Prism-Agents decides who may start a run, and Prism-RAG who may ask a question. What the gateway applies to a model call is the tenant's policy, not a caller's permission: the tenant's permitted models, its limits and its quotas. The store interfaces take no caller for the same reason. A host that offers model calls to callers of its own, as the server package does, authenticates them and resolves the tenant from the credential ([07](07-hosting-observability-and-operations.md)).

## 6. Secrets

Credentials come from the host's secret provider (GW-SEC-1).

```csharp
namespace Prism.Gateway.Hosting;

public interface ISecretProvider
{
    // tenant is null for a reference in the deployment's configuration
    ValueTask<SecretValue> GetAsync(SecretReference reference, string? tenant, CancellationToken ct);
}

public sealed record SecretReference(string Name);

public sealed class SecretValue                                // does not print its value
{
    public string Reveal();
    public string? Version { get; }
    public override string ToString() => "***";
}
```

| Rule | Design |
|---|---|
| What is a secret | A model credential: an API key, a token, a header value of an endpoint that speaks OpenAI's protocol |
| Where one is written down | Nowhere in the gateway. Configuration and tenant settings hold a `SecretReference`. A connection's settings are checked against its provider's schema, which has no field for a credential |
| When a value is fetched | When the client cache builds a client for a tenant and a connection ([03](03-providers-and-catalogue.md)), and never before it is needed |
| How long it is kept (GW-SEC-2) | No longer than `Prism:Gateway:Secrets:MaxAge`, five minutes by default. A cached client expires with its credential, and the credential's version is part of the cache key, so a rotated credential takes effect without a restart |
| A tenant's reference is the tenant's | The provider is always given the tenant whose settings hold the reference. The default provider reads a tenant's reference beneath `Prism:Gateway:Secrets:Tenants:<tenant>:` and nowhere else, so a tenant's settings cannot name a secret of the deployment or of another tenant. A host's provider must scope a tenant's reference in the same way, and the isolation suite has a case for it |
| Where a value never appears (GW-SEC-1) | A model's context, a log, a span, a usage record, an audit record, an export, an exception's message. The gateway adds nothing to the messages of a call, so a credential cannot reach a model through it |
| Masking | Every value that `Reveal` has returned in a process is registered with a masker. The gateway's own log messages and span attributes pass through it, and so does the provider's message that an error-mapping decorator puts in an exception. A test captures all output of calls made with fixture secrets, and searches it for them |
| The default provider | Reads references from .NET configuration, which covers environment variables, mounted files and a key-vault configuration provider |
| In the suite | Prism-Agents registers an adapter over its own secret provider, and Prism-RAG one over its secret store, so a deployment has one place for secrets |

## 7. The endpoint guard

An endpoint that comes from a tenant's settings passes a guard that the host supplies, before any connection is made (GW-SEC-3). Without it a tenant could point a connection at the deployment's own network, and read what answers there.

```csharp
namespace Prism.Gateway.Hosting;

public interface IEndpointGuard
{
    // May this tenant name this endpoint? Asked when settings are written, and again when a client is built.
    ValueTask<EndpointVerdict> CheckEndpointAsync(string tenant, Uri endpoint, CancellationToken ct);

    // May the gateway connect to this resolved address for that endpoint? Asked when a connection is opened.
    EndpointVerdict CheckAddress(string tenant, Uri endpoint, IPAddress address);
}

public readonly record struct EndpointVerdict(bool Allowed, string? Reason);
```

| Endpoint | Whose | Guarded |
|---|---|---|
| `Prism:Gateway:Connections:<name>:Endpoint` | The operator's | No. It is trusted: a local Ollama, or a private endpoint of the deployment |
| The default endpoint of a provider package | The package's | No |
| `TenantConnection.Endpoint` in a tenant's settings | A tenant's | Yes |
| An endpoint that a tenant supplied to a host, which reaches the gateway through `IConnectionSource` | A tenant's | Yes. The source says which of its connections carry one ([03](03-providers-and-catalogue.md)) |

| Rule | Design |
|---|---|
| Checked when settings are written | `CheckEndpointAsync`. A refused endpoint fails the write with `EndpointBlockedException`, code `endpoint.blocked`, so a tenant learns at once and not at its first call |
| Checked again when a connection is made | `CheckEndpointAsync` when the client is built, because the guard's rules can have changed; and `CheckAddress` for the address that the name resolved to, each time a connection is opened |
| The address that was checked is the address that is used | A provider package resolves the name once, inside its connect callback, asks `CheckAddress` for each address, and opens the socket itself to one that passed. There is no second resolution for a rebinding attack to win. The three shipped packages share one source file for this |
| Redirects | A client for a tenant's endpoint follows none. A model endpoint has no reason to redirect, and each hop would be a destination that nobody checked |
| The default refuses | Where no guard is registered, every tenant endpoint is refused, at the write and at the connection. A tenant can still bring its own credential for a deployment's connection, or its own connection to a provider's default endpoint: neither supplies an endpoint |
| The suite's rules | Prism-Agents registers its outbound guard behind this interface, so a deployment of the suite has one guard. That guard follows the rules and the test vectors that the suite contract shares between the products: loopback, private, carrier-grade, link-local and metadata, reserved and multicast addresses are refused, in IPv4 and IPv6; an IPv4 address inside an IPv6 one is judged as that IPv4 address; an address with credentials in it is refused; the operator can allow a named host ([Prism-Agents, 06](../../Prism-Agents/design/06-tools-and-guardrails.md), section 8). A host without Prism-Agents implements the interface under the same rules |
| A third party's provider | Must ask the guard before it connects to a tenant's endpoint. The engine part of the isolation suite points a tenant's connection at a loopback address through each registered provider, and expects `endpoint.blocked` |
| A refusal | Is not transient: `Retryable` is false. It is audited as `endpoint.blocked`, at most once a minute for a tenant and a connection |
| When the guard cannot decide | It throws, or a name does not resolve: the connection is refused (GW-SEC-9) |

## 8. Transport

| Rule (GW-SEC-4) | Design |
|---|---|
| TLS by default | Every connection that the gateway opens uses TLS: to a provider and to PostgreSQL |
| Plain text is said out loud | A plain-text endpoint needs `AllowInsecureTransport` on that connection, written out. No package sets it by itself, not even for a local Ollama, and the start-up error for a plain-text endpoint names the setting ([01](01-solution-structure-and-contracts.md), section 6) |
| The start-up log | Names each connection that is plain text |
| A tenant's connection | Is plain text only when the tenant's connection and the deployment's `Prism:Gateway:Tenancy:AllowTenantInsecureTransport` both say so (section 2) |
| Certificates | Are validated by the platform's rules. The gateway has no setting that turns validation off |
| PostgreSQL | The connection must ask for TLS with verification of the server. A connection string that does not is refused at start-up unless `Prism:Gateway:Stores:PostgreSql:AllowInsecureTransport` is true |

## 9. Content

| Rule | Design |
|---|---|
| Content is left out of telemetry unless both turn it on (GW-SEC-5) | Prompt and response content reaches a span only when `Prism:Gateway:Telemetry:CaptureContent` is true **and** the tenant's `CaptureContent` is true. Without both, a span carries sizes, counts and identifiers |
| The instrumentation's own switch is set explicitly | The instrumentation of `Microsoft.Extensions.AI` has a switch of its own, `EnableSensitiveData`, which an environment variable can turn on. The gateway sets that property itself, on every telemetry decorator it builds, from the rule above, so the environment cannot override a tenant. The choice is part of the client cache key |
| A usage record holds none (GW-USE-6) | It has no field for a prompt, a response or an error message, and its tags are limited to identifiers ([04](04-usage-cost-and-quotas.md), section 2) |
| Logs hold none | A log message carries identifiers, counts, durations and codes. A provider's error message can quote a request, so the gateway logs a failure's code and the provider's request id, and leaves the message in the exception that the consumer receives |
| The audit trail holds none | Section 10 |

**Redaction (GW-SEC-6).** A host can register one redactor, with `UseRedactor<T>()`. None is registered by default.

```csharp
namespace Prism.Gateway.Hosting;

public interface IRedactor
{
    string Redact(string text, RedactionContext context);
}

public sealed record RedactionContext(RedactionPurpose Purpose, string? Tenant);
public enum RedactionPurpose { ModelCall, Telemetry }
```

| Purpose | When it runs | Default |
|---|---|---|
| `ModelCall` | `RedactionChatClient` rewrites the text of outbound messages before they are sent. It sits above the telemetry decorator, so a span that records content records what was sent ([02](02-call-pipeline.md)) | Off. `Prism:Gateway:Redaction:Outbound` turns it on. Masking what a model is sent changes what the model can do, so it is a decision and not a default |
| `Telemetry` | Before captured content is put on a span | On whenever a redactor is registered and content is captured. A client captures content only when no redactor is registered, or when outbound redaction is on, so that what is captured is what was redacted. Otherwise it captures none |

| Rule | Detail |
|---|---|
| What is rewritten | Text content. Embedding inputs are not redacted: an embedding of masked text is an embedding of other text |
| The redactor is the host's | Prism-Agents registers its own behind this interface, so one set of patterns serves a deployment |
| When it throws | With the purpose `ModelCall` the call fails with `gateway.unavailable`, and the text is not sent unredacted. With the purpose `Telemetry` the content is left off the span, and the call goes on (section 11) |

## 10. Audit

A change of settings, a change of prices and a refused authorisation are written to the audit trail of the deployment, through an interface. The gateway keeps no audit store of its own (GW-SEC-8).

```csharp
namespace Prism.Gateway.Hosting;

public interface IGatewayAuditSink
{
    ValueTask WriteAsync(GatewayAuditRecord record, CancellationToken ct);
}

public sealed record GatewayAuditRecord
{
    public required string Tenant { get; init; }              // "$system" for what belongs to no tenant
    public required DateTimeOffset At { get; init; }          // UTC
    public required string ActorKind { get; init; }           // user, service or system
    public required string ActorId { get; init; }
    public required string Action { get; init; }
    public required string TargetKind { get; init; }
    public required string TargetId { get; init; }
    public required string Outcome { get; init; }             // success, failure or denied
    public string? RunId { get; init; }
    public string? TraceId { get; init; }
    public IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>();
}
```

| Action | Written by | Target | Details |
|---|---|---|---|
| `settings.change` | `UpdateSettingsAsync` | The tenant | The names of the fields that changed; the old and the new version |
| `quota.change` | `UpdateQuotasAsync` | The tenant | The kinds that changed, with the old and the new limit |
| `prices.change` | The gateway, when a new price table takes effect | The price table, under `$system` | The old and the new price version; the keys that changed |
| `connection.check` | `CheckConnectionAsync` | The connection | The provider; the code of the result |
| `tenant.delete` | `DeleteTenantAsync` | The tenant | The rows removed, by kind |
| `tenant.export` | `ExportTenantAsync` | The tenant | The files and their row counts |
| `usage.read_all_tenants` | `SumAllTenantsAsync` | The query | The range and the grouping |
| `authorization.refused` | Every authorisation check | The operation | The permission |
| `endpoint.blocked` | The caller of the endpoint guard | The connection | The endpoint's host; the reason |

| Aspect | Design |
|---|---|
| The record | The shape of the suite contract: the tenant, the actor, the action, the target, the outcome, the time in UTC, the run and the trace. The sequence and the hash of a chained trail are added by the store that keeps it |
| No content, no secret | `Details` holds identifiers, counts, versions and the names of fields. It never holds the value of a setting, because a value can be an endpoint or a reference |
| Where records go | The default sink writes a structured log record under the category `Prism.Gateway.Audit`. Prism-Agents registers an adapter that appends to its audit store, which is the one trail of a deployment of the suite (open question 7 of the requirements) |
| Before the change | A record is written before the change it records, and names what is about to change. Where the change then fails, a second record with the outcome `failure` follows. A change is therefore never without a record |
| When the sink fails | A management operation whose record cannot be written is refused with `gateway.unavailable`, and changes nothing. `prices.change` and `endpoint.blocked` record what has already happened: their write is tried three times, and a failure is logged as an error |
| What is not audited | A model call: it is metered and traced, and a consumer audits what it does with it. A read of one tenant's own usage or settings: it needs a permission, and a refusal of it is audited |

## 11. Failing closed

When a tenant check, a policy or a quota cannot be evaluated, because of an error or a timeout, the call is refused (GW-SEC-9). Each check's timeout is stated once, in `TimeoutInventory` (public, in `Prism.Gateway.Diagnostics`), which the call sites read; `TimeoutCoverageTests` holds each default equal to its option's, every I/O interface of the abstractions to a row, and the source free of literal timeouts. The documentation publishes it ([inventories](../docs/reference/inventories.md)).

| Check | When it cannot be evaluated |
|---|---|
| The tenant of a request | A request with no tenant, or a malformed one, is refused before anything else |
| A tenant's settings cannot be read, and the cached entry has expired | The client is refused: `GatewayUnavailableException`, code `gateway.unavailable`. A retry can succeed. The same holds for stored settings in a format that the release cannot read |
| The capabilities of a model | A model with no descriptor is unknown, and is refused with `model.unknown`. It is not assumed to be capable |
| The quota counters cannot be read in time | The call is refused with `gateway.unavailable` once the entry is older than `MaxStaleness` ([04](04-usage-cost-and-quotas.md), section 9.2) |
| A cost quota, for a model without a price | The call is refused with `model.not_permitted` |
| The secret provider fails or does not answer | No client is built: `gateway.unavailable`. A call is never sent without its credential, or with one that is past its maximum age |
| The endpoint guard throws, or a name does not resolve | The connection is refused: `endpoint.blocked`. With no guard registered, every tenant endpoint is refused |
| The authorizer throws or does not answer | The operation is refused: `gateway.forbidden`. With no authorizer registered, nothing is granted |
| The audit sink fails for a management change | The change is not made: `gateway.unavailable` |
| Outbound redaction is on, and the redactor throws | The call fails with `gateway.unavailable`. The text is not sent |
| Whether content may be captured cannot be decided, or the redactor fails for telemetry | No content is captured. The call goes on |

An optional component is the opposite case. A telemetry exporter, a usage sink, the usage recorder, the ledger's append, the roll-up and a quota warning can each fail without failing a call (GW-NFR-REL-1, GW-USE-5): none of them decides whether something is allowed. The line runs through the store. A ledger that cannot take an append costs records and no call. A store that cannot answer a quota read or a settings read refuses calls, because that read is a decision.

## 12. What leaves the deployment

The gateway sends data to the providers that the operator and the tenant configured, and to no one else. It sends nothing to its authors (GW-SEC-10).

| Destination | What is sent | Chosen by |
|---|---|---|
| A provider's endpoint | The content of a call: messages, tool declarations, embedding inputs; and the credential | The operator, in a deployment's connection; or a tenant, in its own, through the guard |
| PostgreSQL | Usage records, counters and settings | The operator |
| What the host's own implementations reach: the secret provider, the authorizer, the audit sink, the usage sinks, the connection source | What each interface carries. None of them carries content | The host |
| A telemetry backend | Spans, metrics and logs, with content only under section 9 | The operator. The core emits through `System.Diagnostics` and references no exporter |

Nothing else is contacted. The gateway makes no update check and no licence check, reports no usage to anyone, and downloads no prices, no model tables and no tokenizer data at run time: what it needs of these ships in its packages or is the operator's configuration. Listing the models of a connection asks that connection's own endpoint. A test runs every pipeline with every outbound connection refused, apart from the scripted provider and the database, and asserts that none was attempted.

## 13. Threat model

| # | Threat | Mitigations |
|---|---|---|
| T1 | A tenant reads another tenant's usage, settings or counters through a crafted or guessed identifier | The six layers of section 3. A thing of another tenant is unknown, not forbidden. The isolation suite |
| T2 | A tenant's call goes out under another tenant's credential | The tenant is in every request, and nothing is ambient. The client cache is keyed by the tenant, and only it calls a provider's factory |
| T3 | A tenant's endpoint points at the deployment's own network, or at a cloud metadata address | The endpoint guard, at the write and at the connection. The address that was checked is the one used. No redirects. Without a guard, every tenant endpoint is refused (section 7) |
| T4 | A tenant's settings name a secret of the deployment, and an endpoint of the tenant's own, so that the secret is sent to the tenant | The secret provider is always given the tenant, and a tenant's reference resolves in the tenant's own scope and nowhere else (section 6) |
| T5 | A credential leaks into a log, a span, a usage record, an audit record or an export | Settings hold references. `SecretValue` does not print. Revealed values are masked in the gateway's output. No record has a field for one. The output-capture test |
| T6 | A runaway or hostile consumer exhausts a tenant's money or a provider's capacity | Quotas with a stated overshoot, rate limits for a tenant on a connection, a timeout on every call, bounded retries within the deadline, and a warning before a limit. A consumer adds the budget of its own unit of work |
| T7 | A tenant at its limits degrades the service of other tenants | Buckets, quota entries, counter rows and their locks are a tenant's own. No call waits for the ledger (GW-NFR-SCL-2) |
| T8 | A provider package, or a dependency of one, is compromised | The core references no provider SDK. A provider package receives only the connections of its own provider, with their credentials, and nothing of another's. Versions are pinned, packages are signed and carry a bill of materials, and a known vulnerability blocks a release ([10](10-test-strategy-and-conformance.md)) |
| T9 | A response, or text that a model read, carries instructions | Content is the consumer's to treat as data. The gateway passes it through unchanged, executes nothing in it, invokes no tools (ADR-020) and adds nothing to a call's instructions. The tenant, the credential, the route and the limits of a call are fixed from the request and the settings before the call, and nothing in a response can change them |
| T10 | Prices are tampered with, to hide spend or to inflate it | The price table is the operator's configuration. No management operation and no tenant setting changes it. Every record states its price version, a change is audited, and an invalid table is rejected whole |
| T11 | The ledger is rewritten | The application role has no privilege to change an amount, a model, a time or an outcome, and cannot change the schema. A counter is written only by an append, in the transaction that writes the records. A tenant's deletion is audited |
| T12 | A tenant's settings widen its own rights | Settings can only narrow. A write that would widen is refused, and the rule is applied again on every read (section 2) |
| T13 | Content leaks into telemetry | Capture needs the deployment and the tenant. The instrumentation's switch is set by the gateway and not by the environment. Redaction runs before export. A test inspects what is exported |
| T14 | A caller without the right reads usage across tenants, or changes a tenant's settings | Named permissions, checked through the host's authorizer by the service itself. The default grants nothing. A refusal is audited, and so is every read across tenants |
| T15 | The database credential of the application role is stolen | Row-level security stops a query that names no tenant. It does not stop a holder of the role who names one on purpose. What limits the loss: the database holds no content and no credential, the role cannot change the schema or rewrite a record, the credential comes from the secret provider, and the connection uses TLS |
| T16 | A retried or repeated flush counts usage twice, and refuses a tenant early | An append is idempotent by record id, and the counters move only with the rows that were inserted ([05](05-data-design.md), section 4.1) |
| T17 | A flood of calls fills the recorder and hides other tenants' usage | The channel is bounded and a dropped record is counted and logged. The flooding tenant is refused by its rate limit and its quota before most of its calls reach a provider. An operator alerts on `prism.gateway.usage.dropped` |

## 14. SOC 2 alignment

A library cannot hold a SOC 2 report. The aim, as in Prism-Agents, is that an operator whose service is examined finds the technical controls in the component. The table takes the mapping of the requirements, section 9, and adds where each control is designed and what evidence a release carries. It is a design aid and not an audit opinion.

| Criteria | Control | Requirements | Designed in | Evidence in a release |
|---|---|---|---|---|
| CC6.1 to CC6.3, logical access | Tenant isolation, a tenant's own credentials, authorised management operations | GW-TEN-1 to GW-TEN-4, GW-TEN-8, GW-SEC-7 | Sections 1 to 6; [05](05-data-design.md), sections 3 and 5 | The isolation suite on every store adapter; the authorisation matrix test; the client cache key tests |
| CC6.6 and CC6.7, boundaries and transmission | TLS, a guard on a tenant's endpoints, credentials kept out of content and logs, a known list of destinations | GW-SEC-1, GW-SEC-3, GW-SEC-4, GW-SEC-10 | Sections 6, 7, 8 and 12 | The output-capture test for secrets; the guard cases; the start-up check for plain-text connections; the test with every other connection refused |
| CC7.1 and CC7.2, detection and monitoring | Traces, metrics, health checks, audited changes | GW-OBS-1 to GW-OBS-4, GW-SEC-8 | [07](07-hosting-observability-and-operations.md); section 10 | The telemetry-shape test; the audit scenario test |
| A1, availability | Quotas, rate limits, timeouts, fallback | GW-QTA-1, GW-RES-1 to GW-RES-5, GW-NFR-SCL-2 | [04](04-usage-cost-and-quotas.md), section 9; [02](02-call-pipeline.md) | The quota tests under contention; the retry, deadline and fallback tests; the fairness load test |
| C1, confidentiality | Content kept out of telemetry and out of usage records, retention, deletion | GW-SEC-5, GW-USE-6, GW-USE-9, GW-TEN-6 | Section 9; [04](04-usage-cost-and-quotas.md), sections 2 and 11; [05](05-data-design.md), section 8 | The telemetry inspection test; the record-shape test; the purge test; the deletion and export tests |

The evidence is the result of these tests in a release's pipeline; [10](10-test-strategy-and-conformance.md) specifies the tests. The suite keeps one control mapping for all its components, so that an operator has one document to give an auditor. This table is Prism Gateway's part of it.
