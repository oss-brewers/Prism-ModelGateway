using System.Net;
using System.Text.Json;
using Prism.Gateway.TestDeployment;

namespace Prism.Gateway.IntegrationTests;

/// <summary>One deployment of the reference host's image for the class: PostgreSQL, a scripted provider and the gateway, built from the Dockerfile.</summary>
public sealed class ReferenceHostFixture : IAsyncLifetime
{
    internal ReferenceHostDeployment Deployment { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Deployment = await ReferenceHostDeployment.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (Deployment is not null)
        {
            await Deployment.DisposeAsync();
        }
    }
}

/// <summary>WP-6.5, GW-SRV-4: the image of the reference host.</summary>
[Trait("Category", "Integration")]
public sealed class ReferenceHostImageTests(ReferenceHostFixture fixture) : IClassFixture<ReferenceHostFixture>
{
    private ReferenceHostDeployment Host => fixture.Deployment;

    [Fact]
    public async Task The_image_starts_with_postgresql_and_a_scripted_provider()
    {
        (await Host.Http.GetAsync("health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Host.Http.GetAsync("health/ready")).StatusCode.Should().Be(HttpStatusCode.OK, "the store answers and its schema is supported");
        (await Host.GatewayLogsAsync()).Should().Contain("prism-gateway is listening");
        using var unauthenticated = await Host.Http.PostAsync("v1/chat/completions", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "every model route needs a bearer token");
    }

    [Fact]
    public async Task It_runs_as_a_non_root_user()
    {
        (await Host.InspectAsync(Host.Image, "{{.Config.User}}")).Should().NotBeNullOrWhiteSpace().And.NotBe("0").And.NotBe("root");
        var uid = await Host.ExecInGatewayAsync("id", "-u");
        uid.Should().NotBe("0", "the gateway's process runs as the base image's app user");
        (await Host.ExecInGatewayAsync("stat", "-c", "%u", "/proc/1")).Should().Be(uid, "the process the container started is that user's");
        (await Host.ExecInGatewayAsync("sh", "-c", "touch /app/written 2>/dev/null && echo yes || echo no")).Should().Be("no",
            "the user cannot change the application it runs");
    }

    [Fact]
    public async Task No_secret_is_part_of_the_image()
    {
        var history = await DockerCli.RunAsync("history", "--no-trunc", "--format", "{{.CreatedBy}}", Host.Image);
        var environment = await Host.InspectAsync(Host.Image, "{{json .Config.Env}}");
        foreach (var text in new[] { history, environment })
        {
            text.Should().NotContainAny(["Password=", "sk-", "ApiKey", "SigningKeys", "Secrets__"]);
        }

        (await DockerCli.RunAsync("run", "--rm", "--entrypoint", "sh", Host.Image, "-c", "ls /app | grep -ci -E 'appsettings\\.(development|local)|secrets|\\.pfx|\\.key$' || true"))
            .Should().Be("0", "only appsettings.json, which holds no secret, is published");
    }

    [Fact]
    public async Task Readiness_follows_the_store_check()
    {
        await DockerCli.RunAsync("pause", Host.Postgres);
        try
        {
            await ReferenceHostDeployment.WaitForAsync(async () => (await Host.Http.GetAsync("health/ready")).StatusCode == HttpStatusCode.ServiceUnavailable,
                TimeSpan.FromSeconds(60), "readiness to fail while the store does not answer");
            (await Host.Http.GetAsync("health/live")).StatusCode.Should().Be(HttpStatusCode.OK, "liveness does not depend on the store");
        }
        finally
        {
            await DockerCli.RunAsync("unpause", Host.Postgres);
        }

        await ReferenceHostDeployment.WaitForAsync(async () => (await Host.Http.GetAsync("health/ready")).StatusCode == HttpStatusCode.OK,
            TimeSpan.FromSeconds(60), "readiness to return with the store");
    }

    [Fact]
    public async Task A_chat_call_through_it_is_in_the_ledger()
    {
        var tenant = "image-" + Guid.NewGuid().ToString("N")[..8];
        using var response = await Host.Http.SendAsync(Host.Request(HttpMethod.Post, "v1/chat/completions", ReferenceHostDeployment.Token(tenant),
            new { model = "scripted/chat-model", messages = new[] { new { role = "user", content = "hello" } } }));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString().Should().Be(ReferenceHostDeployment.ReplyText);

        await ReferenceHostDeployment.WaitForAsync(async () => await Host.CountAsync(
                $"SELECT count(*) FROM prism_gateway.usage_records WHERE tenant_id = '{tenant}' AND connection = 'scripted' AND model = 'chat-model' AND input_tokens = 7 AND output_tokens = 2") == 1,
            TimeSpan.FromSeconds(30), "the call's usage record in the ledger");
        (await Host.ScriptedLogAsync()).Should().Contain("POST /v1/chat/completions", "the call reached the scripted provider");
    }
}
