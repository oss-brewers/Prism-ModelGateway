// Two tenants on one gateway (design 03): each has its own credential for the shared connection, a list of permitted models, a daily token quota
// and a rate limit. A scripted model stands in for the vendor's, so the sample runs anywhere; replace it with AddAnthropic(), AddOpenAI() or AddOllama().
using System.Security.Claims;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prism.Gateway;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Providers;
using Prism.Gateway.Testing;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    // Each tenant's key for the connection `vendor`, read in that tenant's scope only. In production these come from environment variables or a vault.
    ["Prism:Gateway:Secrets:Tenants:acme:vendor-key"] = "acme-key-from-a-vault",
    ["Prism:Gateway:Secrets:Tenants:globex:vendor-key"] = "globex-key-from-a-vault",
});
var vendor = new ScriptedModelProvider("vendor");
vendor.AddChatModel("fast", new ScriptedChatClient(new ScriptedResponse { Text = "A quick answer.", Repeat = true })); // 10 + 5 tokens a call
vendor.AddChatModel("smart", new ScriptedChatClient(new ScriptedResponse { Text = "A considered answer.", Repeat = true }));
builder.Services.AddPrismGateway(builder.Configuration)
    .AddModelProvider(vendor)
    .AddDefaultConnection(new DefaultConnectionRegistration("vendor", vendor.Id))
    .UseAuthorizer<OperatorAuthorizer>();
using var host = builder.Build();
await host.StartAsync();

// The operator sets each tenant up once, through the management API (or `prism-gateway`, or the HTTP management routes).
var admin = host.Services.GetRequiredService<IGatewayAdministration>();
var ownKey = new Dictionary<string, TenantConnection> { ["vendor"] = new() { Credential = new SecretReference("vendor-key") } };
await admin.UpdateSettingsAsync(OperatorAuthorizer.Operator, "acme", new TenantModelSettings
{
    Connections = ownKey,
    PermittedModels = ["vendor/fast"],
    RateLimits = new Dictionary<string, ConnectionRateLimit> { ["vendor"] = new(RequestsPerMinute: 2, TokensPerMinute: null) },
}, 0, default);
await admin.UpdateSettingsAsync(OperatorAuthorizer.Operator, "globex", new TenantModelSettings { Connections = ownKey, PermittedModels = ["vendor/fast", "vendor/smart"] }, 0, default);
await admin.UpdateQuotasAsync(OperatorAuthorizer.Operator, "globex", new TenantQuotas { TokensPerDay = 30 }, default);

var gateway = host.Services.GetRequiredService<IModelGateway>();
async Task Ask(string tenant, string model)
{
    try
    {
        var chat = await gateway.GetChatClientAsync(ModelRequest.For(model, feature: "sample.multitenant") with { Tenant = tenant }, default);
        Console.WriteLine($"{tenant,-7} {model,-13} ok: {(await chat.GetResponseAsync("Hello")).Text}");
    }
    catch (ModelException refused)
    {
        Console.WriteLine($"{tenant,-7} {model,-13} refused: {refused.Code}");
    }
}

await Ask("acme", "vendor/fast");
await Ask("acme", "vendor/smart");  // not on acme's list
await Ask("acme", "vendor/fast");
await Ask("acme", "vendor/fast");   // the third request in a minute: over acme's rate limit of 2
await Ask("globex", "vendor/smart");
await Ask("globex", "vendor/smart");
await Ask("globex", "vendor/fast"); // 30 tokens used: globex's daily quota is spent
await host.StopAsync();

/// <summary>Grants the management permissions to the sample's operator only. A real host checks its identity provider's claims.</summary>
internal sealed class OperatorAuthorizer : IGatewayAuthorizer
{
    public static ClaimsPrincipal Operator { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "sample-operator"), new Claim(ClaimTypes.Role, "gateway-operator")], "sample"));

    public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
        ValueTask.FromResult(caller.IsInRole("gateway-operator"));
}
