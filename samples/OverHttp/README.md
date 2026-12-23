# Over HTTP

The server package (`Prism.Gateway.Server`) maps OpenAI-shaped routes, `/v1/chat/completions` and `/v1/embeddings`, so a caller that is not .NET code, or that already uses a vendor's client, calls the gateway as it would call the vendor (`Program.cs`).

`dotnet run` starts the server on a free local port, then calls it with the OpenAI .NET client: one call, one streamed call, and one call with an unknown key, which is refused with HTTP 401.

- **The model** is a gateway reference, `connection/model`, so the gateway's catalogue, routes, quotas and metering apply as they do in process.
- **The tenant** comes from the caller's identity: `ClaimTenantFromPrincipal` reads the claim `prism_tenant`. The sample maps two fixed API keys to tenants; a real host validates its identity provider's tokens with `AddJwtBearer()`. See `src/Prism.Gateway.Host` for the reference host.
- **Needs:** nothing. A scripted model stands in for the vendor's.
