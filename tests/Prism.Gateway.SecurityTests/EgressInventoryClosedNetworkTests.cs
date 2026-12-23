using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Prism.Gateway.Management;
using Prism.Gateway.TestDeployment;

namespace Prism.Gateway.SecurityTests;

/// <summary>GW-SEC-10, the second case of WP-5.5: the reference host's image on a Docker network closed to everything but its configured
/// provider and its store. Nothing the gateway does needs any other host: no identity provider (tokens are checked with a configured key), no
/// telemetry endpoint, no update check, no package or tokenizer download.</summary>
public sealed partial class EgressInventoryTests
{
    private static readonly string[] AllPermissions =
    [
        GatewayPermissions.SettingsRead, GatewayPermissions.SettingsWrite, GatewayPermissions.UsageRead, GatewayPermissions.UsageReadAllTenants,
        GatewayPermissions.ConnectionsCheck, GatewayPermissions.TenantsExport, GatewayPermissions.TenantsDelete,
    ];

    [Fact]
    public async Task With_the_network_closed_to_everything_else_every_feature_still_works()
    {
        await using var host = await ReferenceHostDeployment.StartAsync();

        // The network is closed, and the gateway is on it alone: it can reach the provider and the store, and nothing else.
        (await host.InspectAsync(host.ClosedNetwork, "{{.Internal}}")).Should().Be("true");
        (await host.InspectAsync(host.Gateway, "{{range $name, $_ := .NetworkSettings.Networks}}{{$name}} {{end}}")).Trim().Should().Be(host.ClosedNetwork);
        (await Reach(host, "scripted", 80)).Should().BeTrue("the configured provider is on the closed network");
        (await Reach(host, "postgres", 5432)).Should().BeTrue("the store is on the closed network");
        (await Reach(host, "1.1.1.1", 443)).Should().BeFalse("no address outside the closed network is reachable");
        (await Reach(host, "api.openai.com", 443)).Should().BeFalse("no name outside the closed network resolves");

        var tenant = "closed-" + Guid.NewGuid().ToString("N")[..8];
        var caller = ReferenceHostDeployment.Token(tenant);
        var op = ReferenceHostDeployment.Token("operator", everyTenant: true, AllPermissions);

        // Model routes: the catalogue, a chat call whole and streamed, an embedding.
        var models = await Send(host, HttpMethod.Get, "v1/models", caller);
        models.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()).Should().Contain(["scripted/chat-model", "scripted/embed-model"]);

        var chat = await Send(host, HttpMethod.Post, "v1/chat/completions", caller, new { model = "scripted/chat-model", messages = new[] { new { role = "user", content = "hi" } } });
        chat.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString().Should().Be(ReferenceHostDeployment.ReplyText);

        using (var stream = await host.Http.SendAsync(host.Request(HttpMethod.Post, "v1/chat/completions", caller,
                   new { model = "streamer/chat-model", stream = true, messages = new[] { new { role = "user", content = "hi" } } })))
        {
            var events = await stream.Content.ReadAsStringAsync();
            stream.StatusCode.Should().Be(HttpStatusCode.OK, events);
            var text = string.Concat(events.Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal))
                .Select(l => JsonDocument.Parse(l[6..]).RootElement.GetProperty("choices"))
                .Where(c => c.GetArrayLength() > 0 && c[0].GetProperty("delta").TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                .Select(c => c[0].GetProperty("delta").GetProperty("content").GetString()));
            text.Should().Be(ReferenceHostDeployment.StreamedText);
            events.Should().Contain("data: [DONE]");
        }

        var embedding = await Send(host, HttpMethod.Post, "v1/embeddings", caller, new { model = "scripted/embed-model", input = "hello" });
        embedding.GetProperty("data")[0].GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).Should().Equal(ReferenceHostDeployment.Vector);

        // Management routes: settings, quotas, a connection check, usage, sums, export and deletion.
        using (var put = host.Request(HttpMethod.Put, $"manage/tenants/{tenant}/settings", op, new { captureContent = false }))
        {
            put.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
            using var written = await host.Http.SendAsync(put);
            written.StatusCode.Should().Be(HttpStatusCode.OK, await written.Content.ReadAsStringAsync());
        }

        (await Send(host, HttpMethod.Get, $"manage/tenants/{tenant}/settings", op)).GetProperty("version").GetInt32().Should().Be(1);
        (await Status(host, HttpMethod.Put, $"manage/tenants/{tenant}/quotas", op, new { tokensPerDay = 100_000 })).Should().Be(HttpStatusCode.NoContent);
        (await Send(host, HttpMethod.Get, $"manage/tenants/{tenant}/quotas", op)).ValueKind.Should().Be(JsonValueKind.Object);
        (await Send(host, HttpMethod.Post, $"manage/tenants/{tenant}/connections/scripted/check", op)).GetProperty("reachable").GetBoolean().Should().BeTrue();

        await ReferenceHostDeployment.WaitForAsync(async () => (await Send(host, HttpMethod.Get, $"manage/tenants/{tenant}/usage", op))
            .GetProperty("records").GetArrayLength() == 3, TimeSpan.FromSeconds(30), "the three calls' usage records");
        (await Send(host, HttpMethod.Get, $"manage/tenants/{tenant}/usage/sums?groupBy=connection", op)).GetArrayLength().Should().BeGreaterThan(0);
        (await Send(host, HttpMethod.Get, "manage/usage/sums", op)).GetArrayLength().Should().BeGreaterThan(0);

        using (var export = await host.Http.SendAsync(host.Request(HttpMethod.Post, $"manage/tenants/{tenant}/export", op)))
        {
            export.StatusCode.Should().Be(HttpStatusCode.OK);
            using var archive = new ZipArchive(await export.Content.ReadAsStreamAsync());
            archive.Entries.Should().NotBeEmpty();
        }

        (await Status(host, HttpMethod.Delete, $"manage/tenants/{tenant}", op)).Should().Be(HttpStatusCode.OK);

        // Every request the provider saw was one it was scripted for, and the gateway logged no failure: nothing it tried was refused.
        (await host.ScriptedLogAsync()).Should().NotContain("\" 404 ");
        (await host.GatewayLogsAsync()).Split('\n').Where(l => l.StartsWith("fail:", StringComparison.Ordinal) || l.StartsWith("crit:", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    private static async Task<bool> Reach(ReferenceHostDeployment host, string address, int port)
    {
        var (exit, _, _) = await DockerCli.TryAsync(TimeSpan.FromSeconds(30), "exec", host.Gateway, "timeout", "5", "bash", "-c", $"echo > /dev/tcp/{address}/{port}");
        return exit == 0;
    }

    private static async Task<JsonElement> Send(ReferenceHostDeployment host, HttpMethod method, string path, string token, object? body = null)
    {
        using var response = await host.Http.SendAsync(host.Request(method, path, token, body));
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {path} answered {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<HttpStatusCode> Status(ReferenceHostDeployment host, HttpMethod method, string path, string token, object? body = null)
    {
        using var response = await host.Http.SendAsync(host.Request(method, path, token, body));
        return response.StatusCode;
    }
}
