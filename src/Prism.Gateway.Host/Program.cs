using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Prism.Gateway;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Host;
using Prism.Gateway.Server;

// The reference host of Prism Gateway (WP-6.5, GW-SRV-4): model routes for callers that are not .NET code, and, when asked for, the management routes.
// PostgreSQL is the store of every shipped host of the Prism AI suite.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddPrismGateway(builder.Configuration)
    .AddAnthropic()
    .AddOpenAI()
    // Endpoints that speak OpenAI's protocol, named by connections in configuration with Provider = openai-compatible.
    .AddModelProvider<Prism.Gateway.Providers.OpenAI.OpenAICompatibleModelProvider>()
    .AddOllama()
    .AddPostgreSqlStores(builder.Configuration)
    .UseAuthorizer<PermissionClaimsAuthorizer>();
builder.Services.AddSingleton<ITenantFromPrincipal>(new ClaimTenantFromPrincipal(builder.Configuration["Prism:Gateway:Host:TenantClaim"] ?? ClaimTenantFromPrincipal.DefaultClaim));

// Bearer tokens from the identity provider that configuration names: Authentication:Schemes:Bearer:Authority, :ValidAudiences.
builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorization(o => o.AddPolicy("gateway", p => p.RequireAuthenticatedUser()));
builder.Services.AddHealthChecks().AddPrismGatewayStore();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapPrismGateway().RequireAuthorization("gateway");
if (builder.Configuration.GetValue("Prism:Gateway:Host:MapManagement", false))
{
    var management = app.MapPrismGatewayManagement().RequireAuthorization("gateway");
    if (builder.Configuration["Prism:Gateway:Host:ManagementHost"] is { Length: > 0 } managementHost)
    {
        management.RequireHost(managementHost);
    }
}

// The operator console under /ui, when Prism:Gateway:Host:WebUI is true: static files that call /manage with the operator's bearer token.
app.MapPrismGatewayWebUI();

app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("{Service} is listening", GatewayTelemetryNames.ServiceName));
await app.RunAsync();
