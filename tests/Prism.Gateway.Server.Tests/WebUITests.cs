using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Prism.Gateway.Host;

namespace Prism.Gateway.Server.Tests;

/// <summary>The reference host serves the operator console under /ui only when asked, with a fallback for deep links and a strict content security
/// policy (src/Prism.Gateway.Host/WebUI.cs).</summary>
public sealed class WebUITests : IDisposable
{
    private const string IndexMarker = "<!-- console index -->";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prism-webui-" + Guid.NewGuid().ToString("N"));

    public WebUITests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "assets"));
        File.WriteAllText(Path.Combine(_root, "index.html"), $"<!doctype html><html><body>{IndexMarker}<div id=\"root\"></div></body></html>");
        File.WriteAllText(Path.Combine(_root, "assets", "index-abc123.js"), "console.log('console');");
        File.WriteAllText(Path.Combine(_root, "favicon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<(WebApplication App, HttpClient Http)> StartAsync(bool? enabled, string? path = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var settings = new Dictionary<string, string?> { [WebUI.PathKey] = path ?? _root };
        if (enabled is { } on)
        {
            settings[WebUI.EnabledKey] = on ? "true" : "false";
        }

        builder.Configuration.AddInMemoryCollection(settings);
        var app = builder.Build();
        app.MapPrismGatewayWebUI();
        app.MapGet("/v1/models", () => "models"); // stands for the gateway's own routes, which the console must not shadow
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task The_console_is_not_served_unless_it_is_switched_on(bool? enabled)
    {
        var (app, http) = await StartAsync(enabled);
        await using var _ = app;
        (await http.GetAsync("/ui/")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.GetAsync("/ui/assets/index-abc123.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.GetAsync("/ui/tenants/acme/settings")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Switched_on_it_serves_the_index_its_files_and_a_deep_link_with_the_security_headers()
    {
        var (app, http) = await StartAsync(true);
        await using var _ = app;

        var index = await http.GetAsync("/ui/");
        index.StatusCode.Should().Be(HttpStatusCode.OK);
        (await index.Content.ReadAsStringAsync()).Should().Contain(IndexMarker);
        AssertSecurityHeaders(index);

        var asset = await http.GetAsync("/ui/assets/index-abc123.js");
        asset.StatusCode.Should().Be(HttpStatusCode.OK);
        asset.Headers.CacheControl!.ToString().Should().Contain("immutable");
        AssertSecurityHeaders(asset);

        var deep = await http.GetAsync("/ui/tenants/acme/settings?tab=quotas");
        deep.StatusCode.Should().Be(HttpStatusCode.OK);
        deep.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await deep.Content.ReadAsStringAsync()).Should().Contain(IndexMarker);
        deep.Headers.CacheControl!.NoCache.Should().BeTrue();
        AssertSecurityHeaders(deep);

        (await http.GetAsync("/ui/favicon.svg")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await (await http.GetAsync("/ui/tenants/acme.corp/settings")).Content.ReadAsStringAsync()).Should().Contain(IndexMarker, "a tenant id with a dot is a deep link, not a file");
        (await http.PostAsync("/ui/tenants", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await (await http.GetAsync("/v1/models")).Content.ReadAsStringAsync()).Should().Be("models", "the console shadows no gateway route");
    }

    [Fact]
    public async Task A_missing_asset_is_a_404_and_not_the_index()
    {
        var (app, http) = await StartAsync(true);
        await using var _ = app;
        (await http.GetAsync("/ui/assets/gone-000.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_base_without_its_slash_redirects_to_the_base_with_it()
    {
        var (app, http) = await StartAsync(true);
        await using var _ = app;
        var response = await http.GetAsync("/ui?x=1");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be("/ui/?x=1");
    }

    [Fact]
    public async Task Switched_on_without_a_built_console_the_host_refuses_to_start_and_says_why()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WebUI.EnabledKey] = "true",
            [WebUI.PathKey] = Path.Combine(_root, "missing"),
        });
        await using var app = builder.Build();
        FluentActions.Invoking(() => app.MapPrismGatewayWebUI()).Should().Throw<InvalidOperationException>().WithMessage("*not built*");
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        csp.Should().Contain("default-src 'self'").And.Contain("frame-ancestors 'none'").And.NotContain("unsafe-inline").And.NotContain("unsafe-eval");
        response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        response.Headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        response.Headers.GetValues("X-Frame-Options").Single().Should().Be("DENY");
    }
}
