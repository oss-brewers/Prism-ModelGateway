# Serving over HTTP

Requirements: section 7.12, `GW-SRV-*`. Design 07.

`PrismAI.Gateway.Server` maps OpenAI-shaped routes, so that callers that are not .NET code, or tools that only speak OpenAI's protocol, can use the gateway. The reference host, `src/Prism.Gateway.Host`, is a complete example.

```csharp
builder.Services.AddPrismGateway(builder.Configuration).AddOpenAI().AddPostgreSqlStores(builder.Configuration).UseAuthorizer<MyAuthorizer>();
builder.Services.AddSingleton<ITenantFromPrincipal>(new ClaimTenantFromPrincipal("prism_tenant"));
builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorization(o => o.AddPolicy("gateway", p => p.RequireAuthenticatedUser()));

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapPrismGateway().RequireAuthorization("gateway");               // /v1/...
app.MapPrismGatewayManagement().RequireAuthorization("gateway");     // /manage/..., if you want it
```

## Model routes

The OpenAPI document of both sets of routes is [docs/reference/openapi.json](../reference/openapi.json). `OpenApiDocumentTests` generates it from the mapped routes and fails when the committed copy is stale.

| Route | Does |
|---|---|
| `POST /v1/chat/completions` | Chat, streamed as server-sent events when `stream` is true. Tools, tool choice and JSON schema output round-trip |
| `POST /v1/embeddings` | Embeddings |
| `GET /v1/models` | The models of the configured and default connections that the caller's tenant may use |

The `model` field takes a model reference (`openai/gpt-4o`), `route:<name>`, or an alias from `Server:ModelAliases` that maps to either. An existing OpenAI client works when pointed at the host with its base address and a bearer token.

**The tenant comes from the caller's credential only.** `ITenantFromPrincipal` maps the authenticated principal to a tenant; `ClaimTenantFromPrincipal` reads a claim, `prism_tenant` by default. A tenant named in a header or in the body is ignored. A request with no authenticated caller, or no tenant, is answered 401 with `gateway.unauthenticated`.

Request headers:

| Header | Meaning |
|---|---|
| `X-Prism-Feature` | The call's feature, when `Server:AllowFeatureHeader` is true (the default). Otherwise, or when it is absent, `Server:DefaultFeature` (`http`) |
| `X-Prism-Lane` | `interactive` (default) or `background` |
| `X-Prism-Run-Id`, `X-Prism-Session-Id` | Tags for the usage record |
| `X-Prism-Timeout-Ms` | The call's deadline, capped at `Server:MaxTimeout` (180 s) |

The response carries `X-Prism-Usage`: the model used, attempts, tokens and cost.

Limits:

- **Body size.** A request body is at most `Server:MaxRequestBytes` (10 MB).
- **Streams.** A caller can hold at most `Server:MaxConcurrentStreamsPerCaller` (32) open streams. One more is answered 429 with `Retry-After`.

## Errors

An error is answered in OpenAI's error shape, with the gateway's code in `error.code`. A failure after a stream has started is sent as a final SSE `error` event.

| Status | Codes |
|---|---|
| 400 | `model.bad_request`, `model.capability_missing`, `gateway.configuration`, `settings.exceeds_deployment` |
| 401 | `gateway.unauthenticated` |
| 403 | `model.not_permitted`, `gateway.forbidden`, `endpoint.blocked` |
| 404 | `model.unknown`, `connection.unknown`, `route.unknown` |
| 412 | `settings.version_conflict` |
| 429 | `model.rate_limited`, `quota.exceeded`, with `Retry-After` |
| 502 | `model.auth_failed`, `model.unavailable`, `model.bad_response` |
| 503 | `gateway.unavailable` |
| 504 | `model.timeout` |

## Management routes

Every management route takes the caller, is authorised through `IGatewayAuthorizer`, and is audited. Map them only where you mean to expose them. The reference host maps them only with `Prism:Gateway:Host:MapManagement`, optionally on one host name.

| Route | Operation | Permission |
|---|---|---|
| `GET /manage/tenants/{tenant}/settings` | Read settings; the version is the `ETag` | `gateway.settings.read` |
| `PUT /manage/tenants/{tenant}/settings` | Write settings; `If-Match` required (428 without, 412 when stale) | `gateway.settings.write` |
| `GET`, `PUT /manage/tenants/{tenant}/quotas` | Read or set quotas | `gateway.settings.read`, `gateway.settings.write` |
| `POST /manage/tenants/{tenant}/connections/{name}/check` | Check a connection | `gateway.connections.check` |
| `GET /manage/tenants/{tenant}/usage`, `/usage/sums` | Records and sums of one tenant | `gateway.usage.read` |
| `GET /manage/usage/sums` | Sums across tenants | `gateway.usage.read_all_tenants` |
| `POST /manage/tenants/{tenant}/export` | A ZIP of the tenant's data | `gateway.tenants.export` |
| `DELETE /manage/tenants/{tenant}` | Delete the tenant's data | `gateway.tenants.delete` |
