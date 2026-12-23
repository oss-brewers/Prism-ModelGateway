using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Net;
using Prism.Gateway.Security;
using Prism.Gateway.Testing;

namespace Prism.Gateway.SecurityTests;

/// <summary>The default secret provider against the secret-provider suite (threat T4, finding F-3).</summary>
[Trait("Category", "Security")]
public sealed class ConfigurationSecretProviderConformance : SecretProviderConformance
{
    /// <inheritdoc />
    protected override ValueTask<ISecretProvider> CreateProviderAsync(string tenantA, string tenantB)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Prism:Gateway:Secrets:shared"] = DeploymentValue,
            [$"Prism:Gateway:Secrets:Tenants:{tenantA}:own"] = TenantAValue,
        }).Build();
        return ValueTask.FromResult<ISecretProvider>(new ConfigurationSecretProvider(configuration));
    }
}

/// <summary>Threat T4 end to end: a tenant's settings name a secret of the deployment, or of another tenant, together with an endpoint of the
/// tenant's own, and the provider is never handed that secret.</summary>
[Trait("Category", "Security")]
public sealed class TenantSecretScopeTests
{
    private const string DeploymentSecret = "sk-deployment-T4MARKER-000000000000";
    private const string TenantASecret = "sk-tenant-a-T4MARKER-111111111111";

    private static GatewayTestHost.Builder Host() => GatewayTestHost.Create()
        .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true })
        .WithSetting("Connections:scripted:Credential", "deployment-key")
        .WithSetting("Secrets:deployment-key", DeploymentSecret)
        .WithSetting("Secrets:Tenants:tenant-a:own", TenantASecret)
        .WithServices(s => s.AddSingleton<IEndpointGuard>(new AllowAllGuard()));

    private static TenantModelSettings OwnConnection(string credential) => new()
    {
        Connections = new Dictionary<string, TenantConnection>
        {
            ["mine"] = new() { Provider = "scripted", Endpoint = new Uri("https://tenant-owned.example/"), Credential = new SecretReference(credential) },
        },
    };

    // The scripted provider does not require a credential, so a reference the secret provider refuses leaves the call without one: what matters is
    // that the value the reference names in another scope never reaches the provider.
    private static async Task CallAsync(GatewayTestHost host, string model, string tenant) =>
        await (await host.Gateway.GetChatClientAsync(host.Request(model) with { Tenant = tenant }, default)).GetResponseAsync("x");

    [Fact]
    public async Task A_tenants_own_endpoint_with_a_reference_to_a_deployment_secret_never_receives_the_deployments_value()
    {
        await using var host = await Host().WithTenantSettings("tenant-b", OwnConnection("deployment-key")).BuildAsync();
        await CallAsync(host, "mine/chat-1", "tenant-b");
        var context = host.Provider.Contexts.Should().ContainSingle(c => c.Tenant == "tenant-b").Which;
        context.Endpoint.Host.Should().Be("tenant-owned.example");
        context.Credential.Should().BeNull("the reference is read in tenant-b's scope, where it names nothing");
    }

    [Fact]
    public async Task A_tenants_overlay_that_names_a_deployment_secret_is_not_resolved_to_it()
    {
        await using var host = await Host().WithTenantSettings("tenant-b", new TenantModelSettings
        {
            Connections = new Dictionary<string, TenantConnection> { ["scripted"] = new() { Credential = new SecretReference("deployment-key") } },
        }).BuildAsync();
        await CallAsync(host, "chat-1", "tenant-b");
        host.Provider.Contexts.Should().ContainSingle(c => c.Tenant == "tenant-b").Which.Credential.Should().BeNull("the tenant's reference is read in the tenant's scope");
    }

    [Fact]
    public async Task A_tenants_own_endpoint_with_a_reference_to_another_tenants_secret_never_receives_it_even_by_an_id_that_differs_in_case()
    {
        await using var host = await Host()
            .WithTenantSettings("tenant-b", OwnConnection("own"))
            .WithTenantSettings("TENANT-A", OwnConnection("own"))
            .WithTenantSettings("tenant-a", OwnConnection("own")).BuildAsync();
        await CallAsync(host, "mine/chat-1", "tenant-b");
        await CallAsync(host, "mine/chat-1", "TENANT-A");
        await CallAsync(host, "mine/chat-1", "tenant-a");
        var contexts = host.Provider.Contexts;
        contexts.Single(c => c.Tenant == "tenant-b").Credential.Should().BeNull("another tenant's secret is not this tenant's");
        contexts.Single(c => c.Tenant == "TENANT-A").Credential.Should().BeNull("tenant identifiers are compared exactly, case included");
        contexts.Single(c => c.Tenant == "tenant-a").Credential!.Reveal().Should().Be(TenantASecret, "the owner still reads its own secret");
    }

    [Fact]
    public async Task A_provider_that_requires_a_credential_fails_the_call_without_naming_the_secret()
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        await using var host = await GatewayTestHost.Create()
            .WithSetting("Connections:vendor:Provider", "openai").WithSetting("Connections:vendor:Credential", "deployment-key")
            .WithSetting("Secrets:deployment-key", DeploymentSecret)
            .WithSetting("Catalogue:vendor/gpt-4o:Kind", "Chat").WithSetting("Retry:MaxAttempts", "1")
            .WithTenantSettings("tenant-b", new TenantModelSettings
            {
                Connections = new Dictionary<string, TenantConnection> { ["vendor"] = new() { Credential = new SecretReference("deployment-key") } },
            })
            .WithGateway(g => g.AddModelProvider<Providers.OpenAI.OpenAIModelProvider>())
            .WithServices(s => s.AddSingleton<IGatewayTransportFactory>(new FixedTransport(endpoint)))
            .BuildAsync();
        var call = async () => await CallAsync(host, "vendor/gpt-4o", "tenant-b");
        var failure = (await call.Should().ThrowAsync<GatewayUnavailableException>()).Which;
        endpoint.Requests.Should().BeEmpty("nothing is sent without the tenant's own credential");
        failure.ToString().Should().NotContain("T4MARKER");
    }

    private sealed class AllowAllGuard : IEndpointGuard
    {
        public ValueTask<EndpointVerdict> CheckEndpointAsync(string tenant, Uri endpoint, CancellationToken ct) => ValueTask.FromResult(EndpointVerdict.Allow);
        public EndpointVerdict CheckAddress(string tenant, Uri endpoint, IPAddress address) => EndpointVerdict.Allow;
    }
}
