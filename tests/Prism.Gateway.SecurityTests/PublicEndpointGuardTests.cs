using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Net;
using Prism.Gateway.Security;
using Prism.Gateway.Testing;

namespace Prism.Gateway.SecurityTests;

/// <summary>The reference guard for tenant endpoints (threat T3, finding F-2).</summary>
[Trait("Category", "Security")]
public sealed class PublicEndpointGuardTests
{
    private static readonly PublicEndpointGuard Guard = new();

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.5")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.10")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.1.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.255")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.9")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::127.0.0.1")]
    [InlineData("64:ff9b::a00:5")]
    [InlineData("100::1")]
    [InlineData("2001::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:a00:5::1")]
    [InlineData("3fff::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("fd00:ec2::254")]
    public void An_address_that_is_not_public_is_refused(string text)
    {
        var address = IPAddress.Parse(text);
        PublicEndpointGuard.IsPublic(address).Should().BeFalse();
        var verdict = Guard.CheckAddress("tenant-a", new Uri("https://api.example.com/"), address);
        verdict.Allowed.Should().BeFalse();
        verdict.Reason.Should().NotContain(text, "a refusal reveals no address");
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.1")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("192.0.1.1")]
    [InlineData("198.17.255.255")]
    [InlineData("198.20.0.1")]
    [InlineData("223.255.255.254")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2001:200::1")]
    [InlineData("2a00:1450:4001::1")]
    public void A_public_unicast_address_is_allowed(string text)
    {
        var address = IPAddress.Parse(text);
        PublicEndpointGuard.IsPublic(address).Should().BeTrue();
        Guard.CheckAddress("tenant-a", new Uri("https://api.example.com/"), address).Should().Be(EndpointVerdict.Allow);
    }

    [Theory]
    [InlineData("http://api.example.com/")]
    [InlineData("https://api.example.com:8443/")]
    [InlineData("https://user:secret@api.example.com/")]
    [InlineData("https://10.0.0.5/")]
    [InlineData("https://[fd00::5]/")]
    [InlineData("https://[::ffff:10.0.0.5]/")]
    [InlineData("https://localhost/")]
    [InlineData("https://metadata.google.internal/")]
    [InlineData("https://printer.local/")]
    [InlineData("https://router.home.arpa/")]
    [InlineData("https://intranet/")]
    [InlineData("ftp://api.example.com/")]
    public async Task An_endpoint_that_is_not_https_on_an_allowed_port_to_a_public_host_is_refused(string endpoint)
    {
        var verdict = await Guard.CheckEndpointAsync("tenant-a", new Uri(endpoint), default);
        verdict.Allowed.Should().BeFalse();
        verdict.Reason.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("https://api.example.com/v1/")]
    [InlineData("https://API.Example.com./")]
    [InlineData("https://8.8.8.8/")]
    [InlineData("https://[2606:4700:4700::1111]/")]
    public async Task An_https_endpoint_on_port_443_to_a_public_host_is_allowed(string endpoint) =>
        (await Guard.CheckEndpointAsync("tenant-a", new Uri(endpoint), default)).Should().Be(EndpointVerdict.Allow);

    [Fact]
    public async Task Other_ports_are_allowed_only_when_the_host_names_them()
    {
        var guard = new PublicEndpointGuard([443, 8443]);
        (await guard.CheckEndpointAsync("tenant-a", new Uri("https://api.example.com:8443/"), default)).Allowed.Should().BeTrue();
        (await guard.CheckEndpointAsync("tenant-a", new Uri("https://api.example.com:9443/"), default)).Allowed.Should().BeFalse();
        FluentActions.Invoking(() => new PublicEndpointGuard([])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new PublicEndpointGuard([0])).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new PublicEndpointGuard([65536])).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task With_the_guard_registered_a_tenants_metadata_endpoint_is_refused_when_the_settings_are_written()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").Grant()
            .WithServices(s => s.AddSingleton<IEndpointGuard>(new PublicEndpointGuard())).BuildAsync();
        var settings = new TenantModelSettings
        {
            Connections = new Dictionary<string, TenantConnection> { ["mine"] = new() { Provider = "scripted", Endpoint = new Uri("https://169.254.169.254/") } },
        };
        await host.Administration.Invoking(a => a.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", settings, 0, default).AsTask())
            .Should().ThrowAsync<EndpointBlockedException>();
    }

    [Fact]
    public async Task A_public_name_that_resolves_to_a_private_address_is_refused_when_the_connection_opens()
    {
        // The name passes the endpoint check; the address it resolves to, here loopback, is refused before a byte is sent.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = new Uri("https://api.example.com/");
        (await Guard.CheckEndpointAsync("tenant-a", endpoint, default)).Allowed.Should().BeTrue();
        var transport = new GatewayTransport(new SocketsTransportFactory(), Guard);
        await transport.Invoking(t => t.ConnectGuardedAsync("tenant-a", "mine", endpoint, new SocketsHttpConnectionContextFactory().Create("localhost", port), default).AsTask())
            .Should().ThrowAsync<EndpointBlockedException>();
        listener.Pending().Should().BeFalse("no connection was opened");
    }
}
