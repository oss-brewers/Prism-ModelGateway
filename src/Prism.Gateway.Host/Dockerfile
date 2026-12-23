# The reference host of Prism Gateway. Build from the folder Prism-Gateway:
#   docker build -f src/Prism.Gateway.Host/Dockerfile -t prism-gateway .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY . .
RUN dotnet publish src/Prism.Gateway.Host/Prism.Gateway.Host.csproj -c Release -o /app --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    OTEL_SERVICE_NAME=prism-gateway
EXPOSE 8080
# The image runs as a non-root user (the base image's 'app' user).
USER $APP_UID
ENTRYPOINT ["dotnet", "Prism.Gateway.Host.dll"]
