using System.Net;
using System.Net.Sockets;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Security;

/// <summary>A reference guard for hosts that let tenants name their own endpoints (design 06, section 7; threat T3): an endpoint must be
/// <c>https</c> on an allowed port (443 unless the host names others), and every address it resolves to must be a public unicast address.
/// Register it with <c>UseEndpointGuard&lt;PublicEndpointGuard&gt;()</c>, or construct it with other ports and register the instance.</summary>
/// <remarks>Refused: loopback, private (RFC 1918), shared (100.64.0.0/10), link-local including the cloud metadata address 169.254.169.254,
/// unique-local and site-local IPv6, multicast, broadcast, reserved, benchmarking and documentation ranges, and the IPv6 forms that carry an IPv4
/// address (IPv4-mapped, IPv4-compatible, NAT64, 6to4 and Teredo), since the address they reach is not the one checked. IPv6 is allowed only from
/// the global unicast range 2000::/3. A host that needs a narrower rule, such as a fixed list of host names, writes its own guard.</remarks>
public sealed class PublicEndpointGuard : IEndpointGuard
{
    private readonly HashSet<int> _ports;

    /// <summary>Allows port 443 only.</summary>
    public PublicEndpointGuard()
        : this([443])
    {
    }

    /// <summary>Allows the given ports.</summary>
    /// <param name="allowedPorts">The ports a tenant's endpoint may use; at least one, each from 1 to 65535.</param>
    public PublicEndpointGuard(IEnumerable<int> allowedPorts)
    {
        ArgumentNullException.ThrowIfNull(allowedPorts);
        _ports = [.. allowedPorts];
        if (_ports.Count == 0)
        {
            throw new ArgumentException("At least one port must be allowed.", nameof(allowedPorts));
        }

        if (_ports.Any(p => p is < 1 or > 65535))
        {
            throw new ArgumentOutOfRangeException(nameof(allowedPorts), "A port is from 1 to 65535.");
        }
    }

    /// <inheritdoc />
    public ValueTask<EndpointVerdict> CheckEndpointAsync(string tenant, Uri endpoint, CancellationToken ct) =>
        ValueTask.FromResult(CheckEndpoint(endpoint));

    /// <inheritdoc />
    public EndpointVerdict CheckAddress(string tenant, Uri endpoint, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return IsPublic(address) ? EndpointVerdict.Allow : EndpointVerdict.Deny("the endpoint resolves to an address that is not public");
    }

    /// <summary>Whether an address is a public unicast address, by the rules in the remarks of <see cref="PublicEndpointGuard"/>.</summary>
    /// <param name="address">The address.</param>
    /// <returns>Whether it is public.</returns>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            return false; // the address reached is the IPv4 one inside, which a separate check would have to see
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicV6(address.GetAddressBytes()),
            _ => false,
        };
    }

    private EndpointVerdict CheckEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri)
        {
            return EndpointVerdict.Deny("the endpoint is not an absolute address");
        }

        if (endpoint.Scheme != Uri.UriSchemeHttps)
        {
            return EndpointVerdict.Deny("the endpoint must use https");
        }

        if (endpoint.UserInfo.Length > 0)
        {
            return EndpointVerdict.Deny("the endpoint must not carry a user name or password");
        }

        if (!_ports.Contains(endpoint.Port))
        {
            return EndpointVerdict.Deny("the endpoint's port is not allowed");
        }

        if (endpoint.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return IPAddress.TryParse(endpoint.DnsSafeHost, out var literal) && IsPublic(literal)
                ? EndpointVerdict.Allow
                : EndpointVerdict.Deny("the endpoint is not a public address");
        }

        if (endpoint.HostNameType != UriHostNameType.Dns)
        {
            return EndpointVerdict.Deny("the endpoint's host is not a name or an address");
        }

        var host = endpoint.IdnHost.TrimEnd('.');
        if (!host.Contains('.', StringComparison.Ordinal) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
        {
            return EndpointVerdict.Deny("the endpoint's host is a local name");
        }

        // The addresses the name resolves to are checked by CheckAddress when a connection opens, and that address is the one used.
        return EndpointVerdict.Allow;
    }

    private static bool IsPublicV4(byte[] a) => !(
        a[0] == 0 ||                                   // 0.0.0.0/8 "this network"
        a[0] == 10 ||                                  // 10.0.0.0/8 private
        (a[0] == 100 && (a[1] & 0xC0) == 64) ||        // 100.64.0.0/10 shared address space
        a[0] == 127 ||                                 // 127.0.0.0/8 loopback
        (a[0] == 169 && a[1] == 254) ||                // 169.254.0.0/16 link-local, cloud metadata
        (a[0] == 172 && (a[1] & 0xF0) == 16) ||        // 172.16.0.0/12 private
        (a[0] == 192 && a[1] == 0 && a[2] == 0) ||     // 192.0.0.0/24 protocol assignments
        (a[0] == 192 && a[1] == 0 && a[2] == 2) ||     // 192.0.2.0/24 documentation
        (a[0] == 192 && a[1] == 88 && a[2] == 99) ||   // 192.88.99.0/24 6to4 relay
        (a[0] == 192 && a[1] == 168) ||                // 192.168.0.0/16 private
        (a[0] == 198 && (a[1] & 0xFE) == 18) ||        // 198.18.0.0/15 benchmarking
        (a[0] == 198 && a[1] == 51 && a[2] == 100) ||  // 198.51.100.0/24 documentation
        (a[0] == 203 && a[1] == 0 && a[2] == 113) ||   // 203.0.113.0/24 documentation
        a[0] >= 224);                                  // 224.0.0.0/4 multicast, 240.0.0.0/4 reserved, broadcast

    private static bool IsPublicV6(byte[] a)
    {
        if ((a[0] & 0xE0) != 0x20)
        {
            return false; // outside 2000::/3: loopback, unspecified, IPv4-compatible, NAT64 64:ff9b::/96, discard, unique-local, link-local, multicast
        }

        if (a[0] == 0x20 && a[1] == 0x01 && a[2] < 0x02)
        {
            return false; // 2001::/23 protocol assignments, Teredo 2001::/32 among them
        }

        if (a[0] == 0x20 && a[1] == 0x01 && a[2] == 0x0D && a[3] == 0xB8)
        {
            return false; // 2001:db8::/32 documentation
        }

        if (a[0] == 0x20 && a[1] == 0x02)
        {
            return false; // 2002::/16 6to4, which carries an IPv4 address
        }

        if (a[0] == 0x3F && a[1] == 0xFF && (a[2] & 0xF0) == 0)
        {
            return false; // 3fff::/20 documentation
        }

        return true;
    }
}
