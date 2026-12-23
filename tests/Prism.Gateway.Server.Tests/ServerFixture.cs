using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Hosting;
using Prism.Gateway.Server;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Server.Tests;

/// <summary>A test server with the gateway, a scripted provider and a test authentication scheme. The credential names the tenant: the header
/// X-Test-Tenant stands for a claim in a bearer token, which the client cannot forge in a real deployment.</summary>
public sealed class ServerFixture : IAsyncDisposable
{
    private ServerFixture(WebApplication app, ScriptedModelProvider provider)
    {
        App = app;
        Provider = provider;
        Client = app.GetTestClient();
    }

    public WebApplication App { get; }
    public ScriptedModelProvider Provider { get; }
    public HttpClient Client { get; }

    public static async Task<ServerFixture> StartAsync(Action<ScriptedModelProvider>? models = null, Action<PrismGatewayServerOptions>? server = null,
        bool mapManagement = true, HashSet<string>? grants = null, Action<IServiceCollection>? services = null, Action<WebApplication>? map = null)
    {
        var provider = new ScriptedModelProvider();
        models?.Invoke(provider);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddPrismGateway(builder.Configuration).AddModelProvider(provider).AddDefaultConnection(new DefaultConnectionRegistration("scripted", "scripted"));
        builder.Services.AddSingleton<ITenantFromPrincipal>(new ClaimTenantFromPrincipal());
        builder.Services.AddSingleton<IGatewayAuthorizer>(new Granting(grants ?? []));
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
        builder.Services.AddAuthorization();
        services?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPrismGateway(server);
        if (mapManagement)
        {
            app.MapPrismGatewayManagement();
        }

        map?.Invoke(app);
        await app.StartAsync();
        return new ServerFixture(app, provider);
    }

    public HttpClient ClientFor(string tenant, string user = "user-1")
    {
        var client = App.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", tenant);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
    }

    private sealed class Granting(HashSet<string> grants) : IGatewayAuthorizer
    {
        public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
            ValueTask.FromResult(grants.Contains(permission));
    }
}

/// <summary>Authenticates a test caller from its headers.</summary>
public sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-User", out var user))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.ToString()) };
        if (Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
        {
            claims.Add(new Claim("prism_tenant", tenant.ToString()));
        }

        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
    }
}
