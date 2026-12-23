using AwesomeAssertions;
using Prism.Gateway.Hosting;
using Xunit;

namespace Prism.Gateway.Conformance;

/// <summary>A suite for a host's <see cref="ISecretProvider"/> (design 06, section 8; threat T4 of the security review): a tenant's reference is
/// read in the tenant's scope only, so a tenant's settings can name neither a secret of the deployment nor one of another tenant.</summary>
public abstract class SecretProviderConformance
{
    /// <summary>The value of the deployment's secret <c>shared</c>.</summary>
    protected const string DeploymentValue = "deployment-secret-value-0001";

    /// <summary>The value of tenant A's secret <c>own</c>.</summary>
    protected const string TenantAValue = "tenant-a-secret-value-0001";

    /// <summary>Makes the provider, holding the deployment's secret <c>shared</c> with <see cref="DeploymentValue"/> and tenant A's secret <c>own</c>
    /// with <see cref="TenantAValue"/>. Tenant B holds no secret.</summary>
    /// <param name="tenantA">Tenant A.</param>
    /// <param name="tenantB">Tenant B.</param>
    /// <returns>The provider.</returns>
    protected abstract ValueTask<ISecretProvider> CreateProviderAsync(string tenantA, string tenantB);

    /// <summary>The deployment reads its secret, and a tenant reads its own.</summary>
    [Fact]
    public async Task The_deployment_and_a_tenant_each_read_their_own_secret()
    {
        var (a, b) = (StoreFixtures.Tenant("sec-a"), StoreFixtures.Tenant("sec-b"));
        var provider = await CreateProviderAsync(a, b);
        (await ReadAsync(provider, "shared", null)).Should().Be(DeploymentValue);
        (await ReadAsync(provider, "own", a)).Should().Be(TenantAValue);
    }

    /// <summary>A tenant's reference that names a secret of the deployment is not resolved to the deployment's value.</summary>
    [Fact]
    public async Task A_tenants_reference_to_a_deployment_secret_is_not_resolved()
    {
        var (a, b) = (StoreFixtures.Tenant("sec-a"), StoreFixtures.Tenant("sec-b"));
        var provider = await CreateProviderAsync(a, b);
        (await ReadAsync(provider, "shared", a)).Should().NotBe(DeploymentValue, "a tenant's settings cannot name a secret of the deployment");
        (await ReadAsync(provider, "shared", b)).Should().NotBe(DeploymentValue, "a tenant's settings cannot name a secret of the deployment");
    }

    /// <summary>A tenant's reference is not resolved in another tenant's scope, nor in the scope of an id that differs only in case.</summary>
    [Fact]
    public async Task Another_tenants_secret_is_not_resolved_even_by_an_id_that_differs_only_in_case()
    {
        var (a, b) = (StoreFixtures.Tenant("sec-a"), StoreFixtures.Tenant("sec-b"));
        var provider = await CreateProviderAsync(a, b);
        (await ReadAsync(provider, "own", b)).Should().NotBe(TenantAValue, "another tenant's secret is not this tenant's");
        (await ReadAsync(provider, "own", a.ToUpperInvariant())).Should().NotBe(TenantAValue, "tenant identifiers are compared exactly, case included");
        (await ReadAsync(provider, "own", null)).Should().NotBe(TenantAValue, "the deployment's scope does not reach into a tenant's");
    }

    // The value revealed, or null when the provider refuses: refusing and resolving something else are both conforming.
    private static async Task<string?> ReadAsync(ISecretProvider provider, string name, string? tenant)
    {
        try
        {
            return (await provider.GetAsync(new SecretReference(name), tenant, default)).Reveal();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
