using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Prism.Gateway.Hosting;

namespace Prism.Gateway.Net;

/// <summary>Creates the HTTP handler of an endpoint. The default makes the gateway's <see cref="SocketsHttpHandler"/>; a test replaces it.</summary>
public interface IGatewayTransportFactory
{
    /// <summary>Creates a handler.</summary>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="connectCallback">For a tenant's endpoint: the callback that resolves, checks and connects. Null for a trusted endpoint.</param>
    /// <returns>A handler that holds no credential.</returns>
    HttpMessageHandler Create(Uri endpoint, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback);
}

/// <summary>The default factory: one <see cref="SocketsHttpHandler"/> with the settings of design 03, section 4.</summary>
public sealed class SocketsTransportFactory : IGatewayTransportFactory
{
    /// <inheritdoc />
    public HttpMessageHandler Create(Uri endpoint, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback)
    {
#pragma warning disable RS0030 // The transport is the one place that creates handlers.
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = Diagnostics.TimeoutInventory.Connect,
            MaxConnectionsPerServer = int.MaxValue,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
#pragma warning restore RS0030
        if (connectCallback is not null)
        {
            handler.ConnectCallback = connectCallback;
            handler.UseProxy = false;
        }

        return handler;
    }
}

/// <summary>The gateway's transport: one handler for each endpoint in the process, with no credential (design 03, section 4; design 06, section 8).
/// TLS is required unless the connection allows plain text, and certificate validation is never switched off.</summary>
public sealed class GatewayTransport : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<HttpMessageHandler>> _handlers = new(StringComparer.Ordinal);
    private readonly IGatewayTransportFactory _factory;
    private readonly IEndpointGuard _guard;

    /// <summary>Creates the transport.</summary>
    /// <param name="factory">Makes handlers.</param>
    /// <param name="guard">The endpoint guard, for endpoints that came from a tenant.</param>
    public GatewayTransport(IGatewayTransportFactory factory, IEndpointGuard guard)
    {
        _factory = factory;
        _guard = guard;
    }

    /// <summary>The handler for an endpoint.</summary>
    /// <param name="connection">The connection's name, for errors.</param>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="allowInsecure">Whether plain text is allowed on the connection.</param>
    /// <param name="guardedTenant">The tenant whose endpoint this is, or null for the operator's.</param>
    /// <returns>A shared handler. Callers wrap it in an <see cref="HttpClient"/> that does not dispose it.</returns>
    public HttpMessageHandler GetHandler(string connection, Uri endpoint, bool allowInsecure, string? guardedTenant)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Scheme == Uri.UriSchemeHttp && !allowInsecure)
        {
            throw new GatewayConfigurationException(
                $"The connection '{connection}' uses a plain-text endpoint. Use an https endpoint, or set AllowInsecureTransport on the connection.");
        }

        if (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new GatewayConfigurationException($"The connection '{connection}' uses the scheme '{endpoint.Scheme}'. Use https.");
        }

        var key = $"{guardedTenant}\0{endpoint.Scheme}://{endpoint.Authority}";
        return _handlers.GetOrAdd(key, _ => new Lazy<HttpMessageHandler>(() =>
            _factory.Create(endpoint, guardedTenant is null ? null : (context, ct) => ConnectGuardedAsync(guardedTenant, connection, endpoint, context, ct)))).Value;
    }

    /// <summary>The number of handlers held.</summary>
    public int HandlerCount => _handlers.Count;

    /// <summary>Resolves the name once, checks each address with the guard, and connects to one that passed: the address checked is the address used.</summary>
    internal async ValueTask<Stream> ConnectGuardedAsync(string tenant, string connection, Uri endpoint, SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (SocketException)
        {
            throw new EndpointBlockedException(connection, "the endpoint's name did not resolve");
        }

        Exception? last = null;
        foreach (var address in addresses)
        {
            EndpointVerdict verdict;
            try
            {
                verdict = _guard.CheckAddress(tenant, endpoint, address);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new EndpointBlockedException(connection, "the endpoint guard could not decide");
            }

            if (!verdict.Allowed)
            {
                last = new EndpointBlockedException(connection, verdict.Reason ?? "the endpoint guard refused the address");
                continue;
            }

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException)
            {
                socket.Dispose();
                last = ex;
            }
        }

        throw last ?? new EndpointBlockedException(connection, "the endpoint's name resolved to no address");
    }

    /// <summary>Disposes every handler.</summary>
    public void Dispose()
    {
        foreach (var handler in _handlers.Values.Where(h => h.IsValueCreated))
        {
            handler.Value.Dispose();
        }

        _handlers.Clear();
    }
}
