using Microsoft.Extensions.Options;
using Prism.Gateway.Audit;
using Prism.Gateway.Configuration;
using Prism.Gateway.Hosting;
using Prism.Gateway.Net;
using Prism.Gateway.Providers;
using Prism.Gateway.Security;

namespace Prism.Gateway.Connections;

/// <summary>Makes the <see cref="ConnectionContext"/> of a tenant on a connection: its credential, fetched for the tenant, its endpoint
/// checked by the guard where a tenant supplied it, and the shared transport (design 03, section 4; design 06, sections 6 and 7).</summary>
internal sealed class ConnectionContextFactory(
    ISecretProvider secrets,
    IEndpointGuard guard,
    GatewayTransport transport,
    GatewayAuditWriter audit,
    IOptionsMonitor<PrismGatewayOptions> options,
    TimeProvider time)
{
    public async ValueTask<ConnectionContext> CreateAsync(string tenant, ResolvedConnection connection, CancellationToken ct)
    {
        var definition = connection.Definition;
        string? guardedTenant = null;
        if (definition.EndpointFromTenant)
        {
            await CheckEndpointAsync(tenant, connection, ct);
            guardedTenant = tenant;
        }

        var allowInsecure = definition.AllowInsecureTransport
            && (definition.Origin != ConnectionOrigin.Tenant || options.CurrentValue.Tenancy.AllowTenantInsecureTransport);
        var handler = transport.GetHandler(definition.Name, connection.Endpoint, allowInsecure, guardedTenant);
        var credential = await FetchCredentialAsync(connection, ct);
        return new ConnectionContext
        {
            Tenant = tenant,
            Name = definition.Name,
            Endpoint = connection.Endpoint,
            Settings = connection.Settings,
            Credential = credential,
            Transport = handler,
            Time = time,
        };
    }

    public async ValueTask CheckEndpointAsync(string tenant, ResolvedConnection connection, CancellationToken ct)
    {
        EndpointVerdict verdict;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Diagnostics.TimeoutInventory.Check);
        try
        {
            verdict = await guard.CheckEndpointAsync(tenant, connection.Endpoint, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            verdict = EndpointVerdict.Deny("the endpoint guard could not decide");
        }

        if (!verdict.Allowed)
        {
            var reason = verdict.Reason ?? "the endpoint guard refused it";
            await audit.EndpointBlockedAsync(tenant, connection.Name, connection.Endpoint.Host, reason, ct);
            throw new EndpointBlockedException(connection.Name, reason);
        }
    }

    private async ValueTask<SecretValue?> FetchCredentialAsync(ResolvedConnection connection, CancellationToken ct)
    {
        var reference = connection.Definition.Credential;
        if (reference is null)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.CurrentValue.Secrets.ReadTimeout);
        try
        {
            return await secrets.GetAsync(reference, connection.CredentialTenant, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SecretNotFoundException) when (connection.CredentialOptional)
        {
            return null;
        }
        catch (Exception ex)
        {
            throw new GatewayUnavailableException(
                $"The credential of the connection '{connection.Name}' could not be read. A retry can succeed.", ex);
        }
    }
}
