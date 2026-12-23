// Compiled into Prism.Gateway.IntegrationTests (ReferenceHostImageTests, WP-6.5) and Prism.Gateway.SecurityTests (EgressInventoryTests, the closed
// network of WP-5.5) as a linked file: the reference host's image, run with the docker CLI on a network that is closed to everything else.
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Prism.Gateway.Stores.PostgreSql;

namespace Prism.Gateway.TestDeployment;

/// <summary>The docker command line. Every container and network a test creates carries the label <c>prism.gateway.tests</c>.</summary>
internal static class DockerCli
{
    public const string Label = "prism.gateway.tests=reference-host";

    public static async Task<(int Exit, string Output, string Error)> TryAsync(TimeSpan timeout, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("docker could not be started: the image tests need Docker.");
        using var cts = new CancellationTokenSource(timeout);
        var output = process.StandardOutput.ReadToEndAsync(cts.Token);
        var error = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"docker {string.Join(' ', arguments)} took longer than {timeout}.");
        }

        return (process.ExitCode, (await output).Trim(), (await error).Trim());
    }

    public static async Task<string> RunAsync(params string[] arguments) => await RunAsync(TimeSpan.FromMinutes(2), arguments);

    public static async Task<string> RunAsync(TimeSpan timeout, params string[] arguments)
    {
        var (exit, output, error) = await TryAsync(timeout, arguments);
        return exit == 0 ? output : throw new InvalidOperationException($"docker {string.Join(' ', arguments)} failed ({exit}): {error}{Environment.NewLine}{output}");
    }
}

/// <summary>The image of the reference host, built once for a test run from src/Prism.Gateway.Host/Dockerfile, or taken from
/// PRISM_GATEWAY_HOST_IMAGE (as <c>./build.ps1 image</c> tags it) when that is set. Docker's layer cache makes a rebuild of unchanged sources quick.</summary>
internal static class ReferenceHostImage
{
    public const string TestTag = "prism-gateway:test";
    private static readonly Lazy<Task<string>> Image = new(BuildAsync);

    public static Task<string> GetAsync() => Image.Value;

    private static async Task<string> BuildAsync()
    {
        if (Environment.GetEnvironmentVariable("PRISM_GATEWAY_HOST_IMAGE") is { Length: > 0 } given)
        {
            return given;
        }

        var root = RepositoryRoot();
        await DockerCli.RunAsync(TimeSpan.FromMinutes(15), "build", "-q", "--label", DockerCli.Label, "-f", Path.Combine(root, "src", "Prism.Gateway.Host", "Dockerfile"), "-t", TestTag, root);
        return TestTag;
    }

    public static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Prism.Gateway.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Prism.Gateway.slnx was not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>A deployment of the reference host's image, as an operator would run it, on a Docker network that is <c>--internal</c>: the
/// gateway's container is attached to that network alone, so the only hosts it can reach are the two others on it: PostgreSQL (alias
/// <c>postgres</c>) and a scripted endpoint that speaks OpenAI's protocol (alias <c>scripted</c>, nginx with canned answers). The scripted
/// container is also on an ordinary network, where it publishes a second port that forwards to the gateway, so that the test can call it.</summary>
internal sealed class ReferenceHostDeployment : IAsyncDisposable
{
    public const string Issuer = "prism-tests";
    public const string Audience = "prism-gateway";
    public const string ReplyText = "scripted reply";
    public const string StreamedText = "scripted stream";
    private const string OwnerPassword = "owner-password-for-tests";
    private const string AppPassword = "app-password-for-tests";
    public static readonly float[] Vector = [0.5f, 0.25f, 0.125f, 1f];
    private static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);

    private readonly string _id = Guid.NewGuid().ToString("N")[..10];
    private readonly List<string> _containers = [];
    private readonly List<string> _networks = [];

    private ReferenceHostDeployment()
    {
    }

    public string ClosedNetwork => $"pgw-closed-{_id}";
    public string FrontNetwork => $"pgw-front-{_id}";
    public string Postgres => $"pgw-postgres-{_id}";
    public string Scripted => $"pgw-scripted-{_id}";
    public string Gateway => $"pgw-gateway-{_id}";
    public string Image { get; private set; } = string.Empty;
    public string OwnerConnectionString { get; private set; } = string.Empty;
    public HttpClient Http { get; private set; } = null!;

    /// <summary>The settings the container is started with: everything a deployment needs, and no secret baked into the image.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Settings() =>
    [
        new("Prism__Gateway__Stores__PostgreSql__ConnectionString", $"Host=postgres;Database=postgres;Username=gateway_app_login;Password={AppPassword};SSL Mode=Disable"),
        // The test's PostgreSQL has no certificate; a deployment keeps the default (VerifyFull) and this switch off.
        new("Prism__Gateway__Stores__PostgreSql__AllowInsecureTransport", "true"),
        new("Prism__Gateway__Host__MapManagement", "true"),
        // Tokens signed with a key of the test's own, so no identity provider has to be reached: the network is closed.
        new("Authentication__Schemes__Bearer__Authority", string.Empty),
        new("Authentication__Schemes__Bearer__ValidIssuer", Issuer),
        new("Authentication__Schemes__Bearer__SigningKeys__0__Issuer", Issuer),
        new("Authentication__Schemes__Bearer__SigningKeys__0__Value", Convert.ToBase64String(SigningKey)),
        new("Prism__Gateway__Connections__scripted__Provider", "openai-compatible"),
        new("Prism__Gateway__Connections__scripted__Endpoint", "http://scripted/v1/"),
        new("Prism__Gateway__Connections__scripted__AllowInsecureTransport", "true"),
        new("Prism__Gateway__Connections__streamer__Provider", "openai-compatible"),
        new("Prism__Gateway__Connections__streamer__Endpoint", "http://scripted/stream/v1/"),
        new("Prism__Gateway__Connections__streamer__AllowInsecureTransport", "true"),
        new("Prism__Gateway__Secrets__scripted", "sk-scripted-000000000000"),
        new("Prism__Gateway__Secrets__streamer", "sk-streamer-000000000000"),
        new("Prism__Gateway__Catalogue__scripted/chat-model__Kind", "Chat"),
        new("Prism__Gateway__Catalogue__scripted/chat-model__Capabilities__0", "Streaming"),
        new("Prism__Gateway__Catalogue__streamer/chat-model__Kind", "Chat"),
        new("Prism__Gateway__Catalogue__streamer/chat-model__Capabilities__0", "Streaming"),
        new("Prism__Gateway__Catalogue__scripted/embed-model__Kind", "Embedding"),
        new("Prism__Gateway__Catalogue__scripted/embed-model__EmbeddingDimensions", "4"),
    ];

    public static async Task<ReferenceHostDeployment> StartAsync()
    {
        var deployment = new ReferenceHostDeployment();
        try
        {
            await deployment.StartCoreAsync();
            return deployment;
        }
        catch (Exception ex)
        {
            var logs = await deployment.GatewayLogsAsync();
            await deployment.DisposeAsync();
            throw new InvalidOperationException($"The reference host did not become ready: {ex.Message}{Environment.NewLine}Its log:{Environment.NewLine}{logs}", ex);
        }
    }

    private async Task StartCoreAsync()
    {
        Image = await ReferenceHostImage.GetAsync();
        var postgresImage = Environment.GetEnvironmentVariable("PRISM_GATEWAY_POSTGRES_IMAGE") is { Length: > 0 } pg ? pg : "postgres:17-alpine";

        await Network(ClosedNetwork, "--internal");
        await Network(FrontNetwork);

        // PostgreSQL: on the closed network for the gateway, and published on the loopback for the test, which migrates it as the owner.
        await Container(Postgres, "run", "-d", "--name", Postgres, "--label", DockerCli.Label, "--network", FrontNetwork, "-p", "127.0.0.1::5432",
            "-e", $"POSTGRES_PASSWORD={OwnerPassword}", postgresImage);
        await DockerCli.RunAsync("network", "connect", "--alias", "postgres", ClosedNetwork, Postgres);

        // The scripted endpoint: canned answers on port 80 for the gateway, and port 8081 forwarding to the gateway for the test.
        await Container(Scripted, "create", "--name", Scripted, "--label", DockerCli.Label, "--network", FrontNetwork, "-p", "127.0.0.1::8081", "nginx:alpine");
        var config = Path.Combine(Path.GetTempPath(), $"pgw-nginx-{_id}.conf");
        await File.WriteAllTextAsync(config, NginxConfig());
        await DockerCli.RunAsync("cp", config, $"{Scripted}:/etc/nginx/nginx.conf");
        File.Delete(config);
        await DockerCli.RunAsync("network", "connect", "--alias", "scripted", ClosedNetwork, Scripted);
        await DockerCli.RunAsync("start", Scripted);

        OwnerConnectionString = $"Host=127.0.0.1;Port={await PortAsync(Postgres, 5432)};Username=postgres;Password={OwnerPassword};Database=postgres;SSL Mode=Disable;Timeout=5";
        await MigrateAsync();

        // The gateway: the closed network and nothing else.
        var run = new List<string> { "run", "-d", "--name", Gateway, "--label", DockerCli.Label, "--network", ClosedNetwork, "--network-alias", "gateway" };
        foreach (var (key, value) in Settings())
        {
            run.Add("-e");
            run.Add($"{key}={value}");
        }

        run.Add(Image);
        await Container(Gateway, [.. run]);

        Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{await PortAsync(Scripted, 8081)}/"), Timeout = TimeSpan.FromSeconds(30) };
        await WaitForAsync(async () => (int)(await Http.GetAsync("health/ready")).StatusCode == 200, TimeSpan.FromSeconds(90), "the gateway to be ready");
    }

    private async Task MigrateAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            try
            {
                await GatewayMigrator.MigrateAsync(OwnerConnectionString, DateTimeOffset.UtcNow, default);
                break;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500); // PostgreSQL is still starting
            }
        }

        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE ROLE gateway_app_login LOGIN PASSWORD '{AppPassword}' NOBYPASSRLS;
            GRANT prism_gateway_app TO gateway_app_login;
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A bearer token, signed with the deployment's key, for a tenant, with management permissions and optionally every tenant.</summary>
    public static string Token(string tenant, bool everyTenant = false, params string[] permissions)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = new Dictionary<string, object>
        {
            ["iss"] = Issuer, ["aud"] = Audience, ["sub"] = "test-" + tenant, ["iat"] = now, ["nbf"] = now - 60, ["exp"] = now + 3600,
            ["prism_tenant"] = tenant, ["prism_permission"] = permissions,
        };
        if (everyTenant)
        {
            payload["prism_operator"] = "true";
        }

        var unsigned = Encode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray()) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(payload));
        return unsigned + "." + Encode(HMACSHA256.HashData(SigningKey, Encoding.ASCII.GetBytes(unsigned)));
    }

    public HttpRequestMessage Request(HttpMethod method, string path, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return request;
    }

    public async Task<long> CountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public Task<string> ScriptedLogAsync() => DockerCli.RunAsync("logs", Scripted);

    public async Task<string> GatewayLogsAsync()
    {
        var (_, output, error) = await DockerCli.TryAsync(TimeSpan.FromSeconds(30), "logs", Gateway);
        return output + Environment.NewLine + error;
    }

    public Task<string> ExecInGatewayAsync(params string[] command) => DockerCli.RunAsync(["exec", Gateway, .. command]);

    public Task<string> InspectAsync(string target, string format) => DockerCli.RunAsync("inspect", "--format", format, target);

    public static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                if (await condition())
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or NpgsqlException)
            {
                // not yet
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Waited {timeout} for {what}.");
            }

            await Task.Delay(500);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Http?.Dispose();
        foreach (var container in Enumerable.Reverse(_containers))
        {
            await DockerCli.TryAsync(TimeSpan.FromMinutes(1), "rm", "-f", "-v", container);
        }

        foreach (var network in _networks)
        {
            await DockerCli.TryAsync(TimeSpan.FromMinutes(1), "network", "rm", network);
        }
    }

    private async Task Network(string name, params string[] options)
    {
        await DockerCli.RunAsync(["network", "create", "--label", DockerCli.Label, .. options, name]);
        _networks.Add(name);
    }

    private async Task Container(string name, params string[] arguments)
    {
        _containers.Add(name);
        await DockerCli.RunAsync(TimeSpan.FromMinutes(5), arguments);
    }

    private static async Task<int> PortAsync(string container, int port)
    {
        var mapping = (await DockerCli.RunAsync("port", container, $"{port}/tcp")).Split('\n')[0].Trim();
        return int.Parse(mapping[(mapping.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
    }

    /// <summary>nginx: the scripted endpoint (OpenAI's chat completions, whole and streamed, embeddings and the model list), and a
    /// forwarding port for the test. A request it was not scripted for is a 404 that the test sees in the access log.</summary>
    private static string NginxConfig()
    {
        const string chunk = """{"id":"chatcmpl-1","object":"chat.completion.chunk","created":1700000000,"model":"chat-model",""";
        var embedding = Convert.ToBase64String(Vector.SelectMany(BitConverter.GetBytes).ToArray());
        return $$$"""
            events {}
            http {
              access_log /dev/stdout;
              resolver 127.0.0.11 valid=5s ipv6=off;
              server {
                listen 80;
                default_type application/json;
                location = /v1/models { return 200 '{"object":"list","data":[{"id":"chat-model","object":"model","created":1700000000,"owned_by":"scripted"},{"id":"embed-model","object":"model","created":1700000000,"owned_by":"scripted"}]}'; }
                location = /stream/v1/models { return 200 '{"object":"list","data":[{"id":"chat-model","object":"model","created":1700000000,"owned_by":"scripted"}]}'; }
                location = /v1/chat/completions { return 200 '{"id":"chatcmpl-1","object":"chat.completion","created":1700000000,"model":"chat-model","choices":[{"index":0,"message":{"role":"assistant","content":"{{{ReplyText}}}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":7,"completion_tokens":2,"total_tokens":9}}'; }
                location = /stream/v1/chat/completions {
                  default_type text/event-stream;
                  return 200 'data: {{{chunk}}}"choices":[{"index":0,"delta":{"role":"assistant","content":"scripted "},"finish_reason":null}]}

            data: {{{chunk}}}"choices":[{"index":0,"delta":{"content":"stream"},"finish_reason":null}]}

            data: {{{chunk}}}"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

            data: {{{chunk}}}"choices":[],"usage":{"prompt_tokens":7,"completion_tokens":2,"total_tokens":9}}

            data: [DONE]

            ';
                }
                location = /v1/embeddings { return 200 '{"object":"list","model":"embed-model","data":[{"object":"embedding","index":0,"embedding":"{{{embedding}}}"}],"usage":{"prompt_tokens":3,"total_tokens":3}}'; }
                location / { return 404 '{"error":{"message":"not scripted","type":"invalid_request_error"}}'; }
              }
              server {
                listen 8081;
                location / {
                  set $gateway http://gateway:8080;
                  proxy_pass $gateway;
                  proxy_buffering off;
                  proxy_http_version 1.1;
                  proxy_read_timeout 60s;
                }
              }
            }
            """;
    }
}
