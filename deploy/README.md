# Deploying Prism Gateway with Docker Compose

This folder runs Prism Gateway on one machine:

- **PostgreSQL 17.** Its data is in a named volume, and the gateway reaches it over verified TLS.
- **A one-shot migration** that applies the schema before the gateway starts.
- **The gateway.** It serves the OpenAI-compatible model routes (`/v1`), the management routes (`/manage`) and the operator console (`/ui`).
- **Ollama,** optionally, for local models.

Everything runs from one image, `ghcr.io/oss-brewers/prism-modelgateway`. It holds the reference host, the `prism-gateway` tool and the console.

| File | What it is |
|---|---|
| `compose.yaml` | The services, volumes and networks |
| `auth-local.yaml`, `auth-oidc.yaml` | Who signs bearer tokens: a key of this machine's own, or an identity provider. `deploy.ps1` picks one |
| `.env.example` | Every setting, explained. `init` copies it to `.env` with generated passwords |
| `secrets.env.example` | Provider keys, as `Prism__Gateway__Secrets__<name>`. `init` copies it to `secrets.env` |
| `config/appsettings.Production.json` | Connections, catalogue, prices and quotas, with no secrets |
| `postgres/` | PostgreSQL's TLS start script, its client rules and the script that makes the gateway's roles |
| `deploy.ps1` | Deploys and operates the stack (PowerShell 7, on Windows, Linux or macOS) |
| `publish-image.ps1` | Builds the image and pushes it to GitHub Container Registry |

`.env`, `secrets.env` and `certs/` hold secrets. `.gitignore` keeps them out of version control, and none of them goes into the image.

## Quick start

You need Docker with Compose v2.24 or later, and PowerShell 7.

```powershell
cd deploy
./deploy.ps1 init        # .env with random passwords and a signing key, secrets.env, and the PostgreSQL certificates
# add your providers' keys to secrets.env, for example: Prism__Gateway__Secrets__openai=sk-...
./deploy.ps1 up          # starts PostgreSQL, migrates, starts the gateway and waits until it is ready
$token = ./deploy.ps1 token -Operator
curl -H "Authorization: Bearer $token" http://127.0.0.1:8080/v1/models
```

Open the console at <http://127.0.0.1:8080/ui/> and paste the token from `./deploy.ps1 token -Operator`.

`init` never overwrites anything. Run it again after deleting a file to make that file again.

## Operating it

| Command | What it does |
|---|---|
| `./deploy.ps1 up` | Starts or updates the stack, migrating first, and waits for `/health/ready` |
| `./deploy.ps1 status` | The services and the gateway's readiness |
| `./deploy.ps1 logs [-Service gateway] [-Follow]` | Logs |
| `./deploy.ps1 migrate [-DryRun]` | Applies pending migrations, or lists them |
| `./deploy.ps1 token [-Tenant acme] [-Operator] [-Permission ...] [-Hours 8]` | A bearer token signed with this machine's key. Prints only the token |
| `./deploy.ps1 update -Tag 1.0.1` | Pulls that image, migrates, and restarts the gateway |
| `./deploy.ps1 cli -- usage report --from 2027-01-01 --to 2027-01-31` | The `prism-gateway` tool, with the gateway's configuration |
| `./deploy.ps1 down` | Stops the stack and keeps the data |
| `./deploy.ps1 down -Volumes -Force` | Stops the stack and **deletes the database** |

Plain Compose works too: `docker compose -f compose.yaml -f auth-local.yaml up -d`.

### Tokens and permissions

The gateway grants a management permission when the token carries it as a `prism_permission` claim:

- for the tenant in its `prism_tenant` claim;
- for any tenant, when it also carries `prism_operator` = `true`.

The permissions:
- `gateway.settings.read` and `gateway.settings.write`
- `gateway.usage.read` and `gateway.usage.read_all_tenants`
- `gateway.connections.check`
- `gateway.tenants.export` and `gateway.tenants.delete`

`./deploy.ps1 token` grants all of them by default. Narrow it with `-Permission`:

```powershell
./deploy.ps1 token -Tenant acme -Permission gateway.usage.read     # acme's usage, nothing else
./deploy.ps1 token -Operator                                        # everything, every tenant
```

A model call (`/v1`) needs only a valid token. The tenant is the `prism_tenant` claim.

## Configuration

- **Connections and models:** edit `config/appsettings.Production.json`, then run `./deploy.ps1 up`. The default connections `openai`, `anthropic` and `ollama` need no entry. Each reads the secret of its own name. Every key is listed in the documentation's configuration reference (`docs/reference/configuration.md`).
- **Secrets:** add `secrets.env` lines of the form `Prism__Gateway__Secrets__<name>=<value>`. Only the gateway container reads this file. A tenant's own secret is `Prism__Gateway__Secrets__Tenants__<tenant>__<name>`.
- **Port and address:** `PRISM_GATEWAY_BIND` and `PRISM_GATEWAY_PORT` in `.env`. The default is `127.0.0.1:8080`.
- **Local models:** set `PRISM_PROFILES=ollama`, uncomment the `ollama` connection in `config/appsettings.Production.json`, and run `./deploy.ps1 up`. Then pull a model: `docker compose exec ollama ollama pull llama3.2:3b`.

## How PostgreSQL is set up

- **Roles.** When the volume is first created, `postgres/initdb/10-prism-roles.sh` creates the two roles of the schema with a login for each:
  - `gateway_owner` runs the migrations and owns the schema.
  - `gateway_app` is the gateway's connection. Row-level security applies to it, and it cannot change the schema.

  Neither login is a superuser, and neither can bypass row-level security. The container's `postgres` superuser is used by nobody else.
- **TLS.** `init` makes a certificate authority of this deployment's own, in `certs/`. It also makes a server certificate for the name `postgres`, signed by that authority:
  - PostgreSQL serves the certificate, and `postgres/pg_hba.conf` refuses any network connection without TLS.
  - The gateway and the migration connect with `SSL Mode=VerifyFull` and trust only that authority. The gateway's default security setting, which refuses PostgreSQL without verified TLS, stays on.
- **Networks.** PostgreSQL and Ollama sit on an internal network. Only the gateway reaches them, and PostgreSQL publishes no port.

The passwords in `.env` are set when the volume is first created. To change one later, change it in PostgreSQL first, then in `.env`, then run `./deploy.ps1 up`. For example:

```powershell
docker compose exec postgres psql -U postgres -d prism -c "ALTER ROLE gateway_app PASSWORD '<new password>'"
```

## Upgrades

```powershell
./deploy.ps1 update -Tag 1.0.1
```

`update` writes the tag to `PRISM_GATEWAY_IMAGE` in `.env`, then:

1. pulls the image;
2. applies the new version's migrations;
3. restarts the gateway, then waits until it is ready.

Migrations within a major version only add to the schema, so a running gateway keeps working while the migrations apply. A gateway refuses to start against a schema version it does not support, and the error names `prism-gateway migrate`.

Pin a version in production (`PRISM_GATEWAY_IMAGE=ghcr.io/oss-brewers/prism-modelgateway:1.0.0`), not `latest`.

## Backups

The data is in the volume `prism-gateway_postgres-data`. Back it up with PostgreSQL's own tools while the stack runs:

```powershell
docker compose exec -T postgres pg_dump -U postgres -d prism -Fc > prism-$(Get-Date -Format yyyyMMdd).dump
# restore into an empty deployment, after ./deploy.ps1 up has created the roles:
docker compose exec -T postgres pg_restore -U postgres -d prism --clean --if-exists < prism-20270101.dump
```

Also back up `.env`, `secrets.env` and `certs/`. Without `.env` the passwords are lost. Without `certs/ca.key` a new server certificate cannot be issued under the same authority.

Usage records are kept for the deployment's retention period. Run the purge from your scheduler, for example daily:

```powershell
./deploy.ps1 cli -- usage purge --connection "Host=postgres;Database=prism;Username=gateway_owner;Password=<owner password>;SSL Mode=VerifyFull;Root Certificate=/prism/certs/ca.crt"
```

## Production

This stack fits one machine. For production:

- **TLS in front.** The gateway speaks plain HTTP on port 8080. Keep it on the loopback, the default, behind a reverse proxy that terminates TLS, such as Caddy, nginx or a cloud load balancer. Or bind it to a private address only.
- **An identity provider.** Set `PRISM_JWT_AUTHORITY` (and `PRISM_JWT_AUDIENCE`) in `.env`; `deploy.ps1` then uses `auth-oidc.yaml`. The gateway reads the provider's signing keys from its discovery document. The provider must put `prism_tenant`, `prism_permission` and, for operators, `prism_operator` into the tokens. Remove `PRISM_JWT_SIGNING_KEY`: anyone who holds it can mint any token.
- **A managed PostgreSQL.** Remove the `postgres` service. Create the two roles and their logins as `postgres/initdb/10-prism-roles.sh` does. Set the connection strings with the provider's CA in `Root Certificate`, keeping `SSL Mode=VerifyFull`.
- **The management routes on a private address.** Set `Prism__Gateway__Host__ManagementHost` so that `/manage` answers only on an internal host name. Or set `PRISM_MAP_MANAGEMENT=false` and `PRISM_WEBUI=false` on the instances that face callers.
- **Secrets from a vault.** Feed `secrets.env` from your secret store, or register a secret provider in your own host.
- **Telemetry.** The gateway sends nothing of its own. To export traces, metrics and logs, set the OpenTelemetry exporter variables, such as `OTEL_EXPORTER_OTLP_ENDPOINT`.

## Publishing the image

```powershell
./deploy/publish-image.ps1                 # builds, tags :<version> and :latest, pushes to ghcr.io/oss-brewers/prism-modelgateway
./deploy/publish-image.ps1 -NoPush         # build and tag only
```

The script signs in to ghcr.io with the GitHub CLI's token, which needs the `write:packages` scope. The token is never printed.

The image's `org.opencontainers.image.source` label names <https://github.com/oss-brewers/Prism-ModelGateway>, so the package appears under that repository. A new package is private until you make it public in its settings.

The Prism-ModelGateway repository's workflow also publishes the image from CI on pushes to master and on `gateway-v*` tags.
