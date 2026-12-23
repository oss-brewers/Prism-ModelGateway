# The reference host of Prism Gateway (WP-6.5, GW-SRV-4), with the prism-gateway tool and the operator console. Build from the folder Prism-Gateway,
# which holds the .dockerignore:
#   ./build.ps1 image                    (tags prism-gateway:dev)
#   docker build -f src/Prism.Gateway.Host/Dockerfile -t prism-gateway .
#   deploy/publish-image.ps1             (tags and pushes ghcr.io/oss-brewers/prism-modelgateway)
#
# One image, three uses:
#   the host (the entrypoint)            docker run ... ghcr.io/oss-brewers/prism-modelgateway
#   the tool                             docker run ... --entrypoint prism-gateway ghcr.io/oss-brewers/prism-modelgateway migrate
#   the console under /ui                Prism__Gateway__Host__WebUI=true
#
# The build stage pins the SDK global.json asks for (11.0.100, feature band 11.0.1xx), so that the image builds with the SDK a developer has;
# the runtime stage floats on the 11.0 line to take its patches.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.100
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0
ARG NODE_IMAGE=node:22.23.5-alpine

# ---------------------------------------------------------------- the operator console (src/Prism.Gateway.WebUI)
FROM ${NODE_IMAGE} AS webui
ENV NPM_CONFIG_UPDATE_NOTIFIER=false \
    NPM_CONFIG_FUND=false \
    NPM_CONFIG_AUDIT=false
WORKDIR /webui
COPY src/Prism.Gateway.WebUI/package.json src/Prism.Gateway.WebUI/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/Prism.Gateway.WebUI/ ./
RUN npm run build

# ---------------------------------------------------------------- the host and the tool
FROM ${SDK_IMAGE} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
WORKDIR /source
COPY . .
RUN dotnet publish src/Prism.Gateway.Host/Prism.Gateway.Host.csproj -c Release -o /app --no-self-contained -p:UseAppHost=false \
 && dotnet publish src/Prism.Gateway.Cli/Prism.Gateway.Cli.csproj -c Release -o /app/cli --no-self-contained -p:UseAppHost=false

FROM ${RUNTIME_IMAGE} AS final
ARG VERSION=0.0.0-dev
ARG REVISION=unknown
ARG CREATED=unknown
LABEL org.opencontainers.image.title="Prism Gateway" \
      org.opencontainers.image.description="Prism Gateway's reference host: OpenAI-compatible model routes, management routes and the operator console over the Prism Gateway engine, with the prism-gateway tool." \
      org.opencontainers.image.source="https://github.com/oss-brewers/Prism-ModelGateway" \
      org.opencontainers.image.url="https://github.com/oss-brewers/Prism-ModelGateway" \
      org.opencontainers.image.documentation="https://github.com/oss-brewers/Prism-ModelGateway/blob/master/deploy/README.md" \
      org.opencontainers.image.vendor="Prism AI" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.created="${CREATED}"
WORKDIR /app
COPY --from=build /app .
COPY --from=webui /webui/dist ./wwwroot/ui
# The tool on PATH, run by the same runtime: docker run --entrypoint prism-gateway <image> migrate
RUN printf '#!/bin/sh\nexec dotnet /app/cli/Prism.Gateway.Cli.dll "$@"\n' > /usr/local/bin/prism-gateway \
 && chmod 755 /usr/local/bin/prism-gateway
# The gateway sends nothing of its own anywhere: no telemetry unless an exporter is configured (GW-SEC-10).
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    OTEL_SERVICE_NAME=prism-gateway
EXPOSE 8080
# The image runs as a non-root user: the base image's 'app' user (APP_UID, 1654). No secret is part of any layer: the connection string's
# password, the providers' keys and the bearer signing key or identity provider come from the environment or mounted configuration at run time.
USER $APP_UID
ENTRYPOINT ["dotnet", "Prism.Gateway.Host.dll"]
