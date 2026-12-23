# Prism Gateway console

A web console for operators of Prism Gateway. It works through the gateway's management routes (`/manage`, design 07, section 7):

- **Tenant settings:** a structured view of connections, permitted connections and models, routes, default models and rate limits. A JSON editor sends the version it read. If someone saved first, the console keeps the edit and offers to load the latest.
- **Quotas:** use against each limit for the current UTC day and month, and editing of the operator's limits.
- **Connection checks:** checks a connection as the tenant would use it, for the connections in the tenant's settings or any name entered.
- **Usage:**
  - Sums over UTC days, grouped by day, model, connection, feature, kind, outcome or tag, with bars.
  - The records themselves, filtered and paged.
  - Sums across every tenant, from the audited cross-tenant route.
- **Export and delete:** downloads the tenant's ZIP export. Deletion needs the tenant id typed exactly.

The console holds no data of its own. Each screen calls the gateway with the operator's bearer token, and the gateway decides what the token grants. The console only displays what it is allowed to see. Settings hold references to secrets, never their values, so the console never sees a secret.

It is a React and TypeScript single-page application built with Vite. Its only runtime dependencies are `react` and `react-dom`.

## Run it against a gateway

The dev server serves the console at `http://localhost:5173/ui/`. It forwards `/manage`, `/v1` and `/health` to a gateway host, so the browser sees one origin.

```powershell
cd src/Prism.Gateway.WebUI
npm ci
$env:PRISM_GATEWAY_URL = 'http://localhost:5000'   # the default
npm run dev
```

### The reference host with its management routes

The reference host (`src/Prism.Gateway.Host`) maps the management routes only when `Prism:Gateway:Host:MapManagement` is true. It needs PostgreSQL, migrated with `prism-gateway migrate` (see `docs/operations.md`). For a local run:

```powershell
# A development token from the .NET user-jwts tool. It writes the signing key into the host's user secrets, for the Development environment.
dotnet user-jwts create --project src/Prism.Gateway.Host --audience prism-gateway `
    --claim prism_operator=true `
    --claim prism_permission=gateway.settings.read --claim prism_permission=gateway.settings.write `
    --claim prism_permission=gateway.usage.read --claim prism_permission=gateway.usage.read_all_tenants `
    --claim prism_permission=gateway.connections.check `
    --claim prism_permission=gateway.tenants.export --claim prism_permission=gateway.tenants.delete

# The host, with the management routes, on port 5000.
dotnet run --project src/Prism.Gateway.Host -e ASPNETCORE_ENVIRONMENT=Development -- `
    --urls http://localhost:5000 `
    --Prism:Gateway:Host:MapManagement=true `
    --Authentication:Schemes:Bearer:Authority= `
    --Prism:Gateway:Stores:PostgreSql:ConnectionString="Host=localhost;Database=prism;Username=gateway_app_login;Password=…" `
    --Prism:Gateway:Stores:PostgreSql:AllowInsecureTransport=true
```

Paste the token `user-jwts` printed into the console's sign-in page. About the token:

- **Authority:** the empty value turns off the identity provider that `appsettings.json` names, so the host validates the token with the key `user-jwts` stored.
- **Claims:** the host's authoriser grants a permission named by a `prism_permission` claim:
  - with `prism_operator=true`, for every tenant;
  - otherwise only for the tenant in `prism_tenant`.

Use a token with only the permissions you need.

`AllowInsecureTransport=true` is for a local database without TLS only. Never set it in a deployment.

## Build

```powershell
./build.ps1 webui      # from Prism-Gateway: npm ci, typegen:check, typecheck, test, licences:check, build
```

or step by step, in this folder:

| Command | What it does |
|---|---|
| `npm run typegen` | Writes `src/api/schema.gen.ts` from `docs/reference/openapi.json`. Commit the result. |
| `npm run typegen:check` | Fails when `schema.gen.ts` is stale, that is when the OpenAPI document changed |
| `npm run typecheck` | TypeScript, strict |
| `npm test` | Vitest and Testing Library, against a fake gateway |
| `npm run licences` | Checks the bundled packages' licences (MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, ISC, 0BSD), and writes `THIRD-PARTY-NOTICES.txt` |
| `npm run licences:check` | Does the same check, and fails when the notices file is not current |
| `npm run build` | Writes `dist/`, with the notices file beside the bundle |

The build serves the console under `/ui/`. Set `PRISM_WEBUI_BASE` at build time to serve it under another path:

```powershell
$env:PRISM_WEBUI_BASE = '/console/'; npm run build
```

## Serving the built console from a host

`dist/` is static files. A host serves them under the base path and answers every other path below the base with `index.html`, because the console's routes, such as `/ui/tenants/acme/usage`, live in the browser. The management routes stay on their own paths (`/manage/...`) at the same origin, so the console needs no CORS.

## Security notes

- **The token** is kept in this tab's session storage only. It is sent only as an `Authorization` header to the console's own origin, never in a URL. Signing out or closing the tab forgets it.
- **Requests** send no cookies (`credentials: 'omit'`), so the console adds no cross-site request risk to the gateway.
- **Display only:** the console reads a token's claims to show who is signed in. It does not verify the token; the gateway does.
- **Local storage** holds only the ids of recently opened tenants.
