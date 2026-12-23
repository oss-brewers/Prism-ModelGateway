# Multi-tenant

One gateway serving two tenants (`Program.cs`). The operator sets each tenant up once through `IGatewayAdministration`:

| | acme | globex |
|---|---|---|
| Credential for the connection `vendor` | its own, `Prism:Gateway:Secrets:Tenants:acme:vendor-key` | its own, `Prism:Gateway:Secrets:Tenants:globex:vendor-key` |
| Permitted models | `vendor/fast` | `vendor/fast`, `vendor/smart` |
| Rate limit | 2 requests a minute on `vendor` | the deployment's |
| Daily token quota | none | 30 tokens |

`dotnet run` prints each request and its outcome: allowed, refused as `model.not_permitted`, refused as `model.rate_limited`, and refused as `quota.exceeded`.

- **Needs:** nothing. A scripted model stands in for the vendor's; replace `AddModelProvider(vendor)` with `AddAnthropic()`, `AddOpenAI()` or `AddOllama()`.
- **Stores:** the in-memory stores, which apply quotas within one process. A deployment of several instances uses `AddPostgreSqlStores(...)`.
- **Who may set tenants up:** `OperatorAuthorizer` stands in for the host's own `IGatewayAuthorizer`, which checks its identity provider's claims.
