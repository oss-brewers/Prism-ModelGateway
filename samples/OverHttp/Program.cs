// Prism Gateway over HTTP (design 09): the server package maps OpenAI-shaped routes, so code that is not .NET, or that already uses a vendor's client,
// calls the gateway as it would call the vendor. The sample starts the server on a free local port, then calls it with the OpenAI .NET client.
// A scripted model stands in for the vendor's, so it runs anywhere.
using System.ClientModel;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;
using Prism.Gateway;
using Prism.Gateway.Server;
using Prism.Gateway.Testing;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var vendor = new ScriptedModelProvider("vendor");
vendor.AddChatModel("fast", new ScriptedChatClient(new ScriptedResponse { Text = "Hello from behind the gateway.", Repeat = true }));
builder.Services.AddPrismGateway(builder.Configuration).AddModelProvider(vendor).AddDefaultConnection(new DefaultConnectionRegistration("vendor", vendor.Id));

// Who is calling, and for which tenant. A real host validates its identity provider's tokens (AddJwtBearer) and reads the tenant from a claim;
// the sample maps two fixed API keys to tenants.
builder.Services.AddSingleton<ITenantFromPrincipal>(new ClaimTenantFromPrincipal());
builder.Services.AddAuthentication(SampleKeys.SchemeName).AddScheme<AuthenticationSchemeOptions, SampleKeys>(SampleKeys.SchemeName, null);
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapPrismGateway().RequireAuthorization();
await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

// The vendor's client, pointed at the gateway. The model is a gateway reference: connection/model.
var client = new ChatClient("vendor/fast", new ApiKeyCredential("key-for-acme"), new OpenAIClientOptions { Endpoint = new Uri($"{address}/v1") });
ChatCompletion completion = await client.CompleteChatAsync("Say hello.");
Console.WriteLine($"acme: {completion.Content[0].Text} ({completion.Usage.InputTokenCount} in, {completion.Usage.OutputTokenCount} out)");

Console.Write("acme, streamed: ");
await foreach (var update in client.CompleteChatStreamingAsync("Say hello."))
{
    foreach (var part in update.ContentUpdate)
    {
        Console.Write(part.Text);
    }
}

Console.WriteLine();
try
{
    await new ChatClient("vendor/fast", new ApiKeyCredential("not-a-key"), new OpenAIClientOptions { Endpoint = new Uri($"{address}/v1") }).CompleteChatAsync("Say hello.");
}
catch (ClientResultException refused)
{
    Console.WriteLine($"unknown key: HTTP {refused.Status}");
}

await app.StopAsync();

/// <summary>The sample's authentication: a bearer key from a fixed table, and the tenant as the claim <c>prism_tenant</c>.</summary>
internal sealed class SampleKeys(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "SampleKey";

    private static readonly Dictionary<string, string> Tenants = new(StringComparer.Ordinal) { ["key-for-acme"] = "acme", ["key-for-globex"] = "globex" };

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || !Tenants.TryGetValue(header["Bearer ".Length..], out var tenant))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, $"{tenant}-app"), new Claim(ClaimTenantFromPrincipal.DefaultClaim, tenant)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
