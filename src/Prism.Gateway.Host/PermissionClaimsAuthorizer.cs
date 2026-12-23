using System.Security.Claims;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Host;

/// <summary>Grants a management permission when the caller's token carries it as a <c>prism_permission</c> claim, for the tenant of its
/// <c>prism_tenant</c> claim, or for any tenant when it carries <c>prism_operator</c> = <c>true</c>. Without a matching claim nothing is granted.</summary>
internal sealed class PermissionClaimsAuthorizer : IGatewayAuthorizer
{
    public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct)
    {
        var hasPermission = caller.FindAll("prism_permission").Any(c => string.Equals(c.Value, permission, StringComparison.Ordinal));
        var operatorWide = string.Equals(caller.FindFirst("prism_operator")?.Value, "true", StringComparison.Ordinal);
        var ownTenant = tenant is not null && string.Equals(caller.FindFirst("prism_tenant")?.Value, tenant, StringComparison.Ordinal);
        return ValueTask.FromResult(hasPermission && (operatorWide || ownTenant));
    }
}
