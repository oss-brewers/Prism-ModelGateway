using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Prism.Gateway.Conformance;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Net;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Storage;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.SecurityTests;

internal static class Support
{
    public static async Task<T> DriveAsync<T>(GatewayTestHost host, Task<T> task)
    {
        for (var i = 0; i < 400 && !task.IsCompleted; i++)
        {
            await Task.Delay(10);
            host.Time.Advance(TimeSpan.FromMilliseconds(500));
        }

        return await task;
    }

    public static async Task DriveAsync(GatewayTestHost host, Task task) => await DriveAsync(host, task.ContinueWith(t => { t.GetAwaiter().GetResult(); return 0; }, TaskScheduler.Default));

    public sealed class Logs : ILoggerProvider
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(Logs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines)
                {
                    owner.Lines.Add(formatter(state, exception) + " " + exception);
                }
            }
        }
    }

    public sealed class Spans : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _activities = [];

        public Spans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Prism.Gateway",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (_activities) { _activities.Add(a); } },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public string TextFor(string tenant)
        {
            lock (_activities)
            {
                var mine = _activities.Where(a => (string?)a.GetTagItem("prism.tenant.id") == tenant).ToList();
                return string.Join("|", mine.SelectMany(a => a.Tags.Select(t => t.Key + "=" + t.Value).Concat(a.Events.Select(e => e.Name))));
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}

[Trait("Category", "Security")]
public sealed class SecretCaptureTests
{
    private const string Secret = "sk-proj-SECRETMARKER0123456789abcdef";

    [Fact]
    public async Task A_known_credential_used_by_calls_failures_and_a_check_appears_in_no_log_span_record_audit_record_export_or_exception()
    {
        var logs = new Support.Logs();
        var audit = new List<GatewayAuditRecord>();
        using var spans = new Support.Spans();
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        await using var host = await GatewayTestHost.Create().WithTenant("secret-tenant")
            .WithSetting("Connections:vendor:Provider", "openai").WithSetting("Connections:vendor:Credential", "vendor-key").WithSetting("Secrets:vendor-key", Secret)
            .WithSetting("Catalogue:vendor/gpt-4o:Kind", "Chat").WithSetting("Retry:MaxAttempts", "1")
            .WithGateway(g => g.AddModelProvider<Providers.OpenAI.OpenAIModelProvider>())
            .WithServices(s =>
            {
                s.AddLogging(l => l.AddProvider(logs));
                s.AddSingleton<IGatewayTransportFactory>(new FixedTransport(endpoint));
                s.AddSingleton<IGatewayAuditSink>(new AuditList(audit));
            })
            .Grant().BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(host.Request("vendor/gpt-4o"), default);
        endpoint.EnqueueChat(ScriptedResponse.WithText("fine"));
        await chat.GetResponseAsync("hello");
        endpoint.EnqueueFailure(new ConformanceFailure(401));
        var refused = await Record.ExceptionAsync(() => chat.GetResponseAsync("again"));
        endpoint.EnqueueFailure(new ConformanceFailure(500));
        var failed = await Record.ExceptionAsync(async () => await (await host.Gateway.GetChatClientAsync(host.Request("vendor/gpt-4o"), default)).GetResponseAsync("x"));
        var check = await host.Administration.CheckConnectionAsync(GatewayTestHost.Operator, "secret-tenant", "vendor", default);
        var records = await RecordsAsync(host);
        var export = await ExportTextAsync(host, "secret-tenant");

        export.Should().Contain("usage_records", "the export holds the tenant's data (finding F-4)");
        endpoint.Requests.Should().Contain(r => r.Headers["Authorization"].Contains(Secret), "the credential was really used");
        var everything = string.Join("\n", logs.Lines) + spans.TextFor("secret-tenant") + JsonSerializer.Serialize(records) + JsonSerializer.Serialize(audit)
            + refused + failed + JsonSerializer.Serialize(check) + export;
        everything.Should().NotContain("SECRETMARKER");
    }

    [Fact]
    public void A_SecretValue_prints_and_serialises_as_a_mask_and_settings_hold_references_only()
    {
        var value = new SecretValue(Secret);
        value.ToString().Should().Be("***");
        JsonSerializer.Serialize(value).Should().NotContain("SECRETMARKER");
        typeof(TenantConnection).GetProperty(nameof(TenantConnection.Credential))!.PropertyType.Should().Be<SecretReference>();
        typeof(ConnectionDefinition).GetProperty(nameof(ConnectionDefinition.Credential))!.PropertyType.Should().Be<SecretReference>();
    }

    // Every file of the tenant's export ZIP, with its name, as text.
    private static async Task<string> ExportTextAsync(GatewayTestHost host, string tenant)
    {
        using var zip = new MemoryStream();
        await host.Administration.ExportTenantAsync(GatewayTestHost.Operator, tenant, zip, default);
        zip.Position = 0;
        using var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Read);
        var text = new System.Text.StringBuilder();
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            text.Append(entry.FullName).Append('\n').Append(await reader.ReadToEndAsync());
        }

        return text.ToString();
    }

    private static async Task<IReadOnlyList<UsageRecord>> RecordsAsync(GatewayTestHost host)
    {
        await host.FlushAsync();
        await host.Services.GetRequiredService<ChannelUsageRecorder>().DrainSinksAsync(default);
        return host.Sink.Records;
    }
}

internal sealed class FixedTransport(HttpMessageHandler handler) : IGatewayTransportFactory
{
    public List<Uri> Endpoints { get; } = [];

    public HttpMessageHandler Create(Uri endpoint, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback)
    {
        lock (Endpoints)
        {
            Endpoints.Add(endpoint);
        }

        return handler;
    }
}

internal sealed class AuditList(List<GatewayAuditRecord> records) : IGatewayAuditSink
{
    public ValueTask WriteAsync(GatewayAuditRecord record, CancellationToken ct)
    {
        lock (records)
        {
            records.Add(record);
        }

        return ValueTask.CompletedTask;
    }
}

[Trait("Category", "Security")]
public sealed class EndpointGuardTests
{
    private static TenantModelSettings OwnEndpoint(string endpoint) => new()
    {
        Connections = new Dictionary<string, TenantConnection> { ["mine"] = new() { Provider = "scripted", Endpoint = new Uri(endpoint) } },
    };

    [Fact]
    public async Task A_tenants_endpoint_with_no_guard_registered_is_refused_and_audited_and_the_operators_endpoint_is_not_guarded()
    {
        var audit = new List<GatewayAuditRecord>();
        await using var host = await GatewayTestHost.Create().WithModel("chat-1")
            .WithTenantSettings("tenant-a", OwnEndpoint("https://10.0.0.5/v1/"))
            .WithServices(s => s.AddSingleton<IGatewayAuditSink>(new AuditList(audit))).BuildAsync();
        var refusal = (await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("mine/chat-1"), default).AsTask()).Should().ThrowAsync<EndpointBlockedException>()).Which;
        refusal.Message.Should().NotContain("10.0.0.5", "no address inside a tenant's network is revealed");
        audit.Should().ContainSingle(r => r.Action == "endpoint.blocked" && r.TargetId == "mine");
        await host.ChatAsync("chat-1"); // the operator's own connection is trusted
    }

    [Fact]
    public async Task One_the_guard_refuses_is_refused_when_the_settings_are_written()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").Grant().BuildAsync();
        await host.Administration.Invoking(a => a.UpdateSettingsAsync(GatewayTestHost.Operator, "tenant-a", OwnEndpoint("https://169.254.169.254/"), 0, default).AsTask())
            .Should().ThrowAsync<EndpointBlockedException>();
    }

    [Fact]
    public async Task The_address_connected_to_is_the_address_checked()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var guard = new RecordingGuard(allowLoopback: true);
        var transport = new GatewayTransport(new SocketsTransportFactory(), guard);
        var endpoint = new Uri($"https://localhost:{port}/");
        await using var stream = await transport.ConnectGuardedAsync("tenant-a", "mine", endpoint, new SocketsHttpConnectionContextFactory().Create("localhost", port), default);
        using var accepted = await listener.AcceptSocketAsync();
        guard.Checked.Should().NotBeEmpty();
        guard.Checked.Should().Contain(((IPEndPoint)accepted.RemoteEndPoint!).Address.MapToIPv6().IsIPv4MappedToIPv6 ? IPAddress.Loopback : ((IPEndPoint)accepted.RemoteEndPoint!).Address);

        var refusing = new GatewayTransport(new SocketsTransportFactory(), new RecordingGuard(allowLoopback: false));
        await refusing.Invoking(t => t.ConnectGuardedAsync("tenant-a", "mine", endpoint, new SocketsHttpConnectionContextFactory().Create("localhost", port), default).AsTask())
            .Should().ThrowAsync<EndpointBlockedException>();
    }

    [Fact]
    public void A_client_for_an_endpoint_follows_no_redirect()
    {
        var handler = (SocketsHttpHandler)new SocketsTransportFactory().Create(new Uri("https://example.invalid/"), null);
        handler.AllowAutoRedirect.Should().BeFalse();
    }

    private sealed class RecordingGuard(bool allowLoopback) : IEndpointGuard
    {
        public List<IPAddress> Checked { get; } = [];
        public ValueTask<EndpointVerdict> CheckEndpointAsync(string tenant, Uri endpoint, CancellationToken ct) => ValueTask.FromResult(EndpointVerdict.Allow);

        public EndpointVerdict CheckAddress(string tenant, Uri endpoint, IPAddress address)
        {
            Checked.Add(address);
            return allowLoopback || !IPAddress.IsLoopback(address) ? EndpointVerdict.Allow : EndpointVerdict.Deny("loopback addresses are refused");
        }
    }
}

/// <summary>Makes the context a connect callback receives, through its non-public constructor.</summary>
internal sealed class SocketsHttpConnectionContextFactory
{
    public SocketsHttpConnectionContext Create(string host, int port)
    {
        var ctor = typeof(SocketsHttpConnectionContext).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).First();
        var args = ctor.GetParameters().Select(p => p.ParameterType == typeof(DnsEndPoint) ? new DnsEndPoint(host, port) : p.ParameterType == typeof(HttpRequestMessage) ? new HttpRequestMessage() : (object?)null).ToArray();
        return (SocketsHttpConnectionContext)ctor.Invoke(args);
    }
}

[Trait("Category", "Security")]
public sealed class TransportSecurityTests
{
    [Fact]
    public void An_http_endpoint_is_refused_without_the_connections_setting_and_no_option_disables_validation()
    {
        var transport = new GatewayTransport(new SocketsTransportFactory(), new Security.DenyTenantEndpointsGuard());
        transport.Invoking(t => t.GetHandler("local", new Uri("http://localhost:11434/"), allowInsecure: false, null)).Should().Throw<GatewayConfigurationException>().WithMessage("*AllowInsecureTransport*");
        transport.GetHandler("local", new Uri("http://localhost:11434/"), allowInsecure: true, null).Should().NotBeNull();
        var handler = (SocketsHttpHandler)new SocketsTransportFactory().Create(new Uri("https://x.invalid/"), null);
        handler.SslOptions.RemoteCertificateValidationCallback.Should().BeNull("the platform's validation is never switched off");
        typeof(Configuration.PrismGatewayOptions).Assembly.GetTypes().SelectMany(t => t.GetProperties()).Select(p => p.Name)
            .Should().NotContain(n => n.Contains("Certificate", StringComparison.OrdinalIgnoreCase) || n.Contains("SkipValidation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_invalid_certificate_is_refused()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            await socket.SendAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray()); // plain text where TLS is expected: no valid certificate
        });
        using var client = new HttpClient(new GatewayTransport(new SocketsTransportFactory(), new Security.DenyTenantEndpointsGuard()).GetHandler("c", new Uri($"https://localhost:{port}/"), false, null), false);
        await client.Invoking(c => c.GetAsync(new Uri($"https://localhost:{port}/"))).Should().ThrowAsync<HttpRequestException>();
    }
}

[Trait("Category", "Security")]
public sealed class ContentCaptureTests
{
    private const string Prompt = "PROMPTMARKER-91c3";
    private const string Answer = "ANSWERMARKER-77ad";

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task A_marker_reaches_a_span_only_when_the_operator_and_the_tenant_both_turned_capture_on(bool operatorSwitch, bool tenantSwitch, bool captured)
    {
        using var spans = new Support.Spans();
        var tenant = $"capture-{operatorSwitch}-{tenantSwitch}".ToLowerInvariant();
        await using var host = await GatewayTestHost.Create().WithTenant(tenant).WithModel("chat-1", ScriptedResponse.WithText(Answer))
            .WithSetting("Telemetry:CaptureContent", operatorSwitch.ToString())
            .WithTenantSettings(tenant, new TenantModelSettings { CaptureContent = tenantSwitch }).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync(Prompt);
        var text = spans.TextFor(tenant);
        text.Contains(Prompt, StringComparison.Ordinal).Should().Be(captured);
        text.Contains(Answer, StringComparison.Ordinal).Should().Be(captured);
    }

    [Fact]
    public async Task One_tenants_consent_does_not_open_anothers_content()
    {
        using var spans = new Support.Spans();
        await using var host = await GatewayTestHost.Create().WithTenant("consenting").WithModel("chat-1", new ScriptedResponse { Text = Answer, Repeat = true })
            .WithSetting("Telemetry:CaptureContent", "true").WithTenantSettings("consenting", new TenantModelSettings { CaptureContent = true }).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync(Prompt);
        await (await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Tenant = "silent" }, default)).GetResponseAsync(Prompt);
        spans.TextFor("silent").Should().NotContain(Prompt).And.NotContain(Answer);
        host.Services.GetRequiredService<ModelClientCache>().Keys.Select(k => (k.Tenant, k.CaptureContent)).Should().BeEquivalentTo([("consenting", true), ("silent", false)]);
    }
}

[Trait("Category", "Security")]
public sealed class FailClosedTests
{
    /// <summary>The committed inventory: every check of the gateway, with the refusal for a throw and for a timeout (design 06, section 11).</summary>
    public static TheoryData<string, bool> Inventory => new()
    {
        { "settings", false }, { "settings", true }, { "connection-source", false }, { "connection-source", true }, { "quota", false }, { "quota", true },
        { "secret", false }, { "secret", true }, { "guard", false }, { "guard", true }, { "redactor", false }, { "redactor", true },
        { "authorizer", false }, { "authorizer", true }, { "audit", false }, { "audit", true },
    };

    [Theory]
    [MemberData(nameof(Inventory))]
    public async Task Every_check_refuses_when_it_throws_and_when_it_times_out(string check, bool hangs)
    {
        async ValueTask<T> Fail<T>(CancellationToken ct)
        {
            if (hangs)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            throw new InvalidOperationException($"{check} is broken");
        }

        var builder = GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).Grant();
        switch (check)
        {
            case "settings":
                var settings = Substitute.For<ITenantSettingsStore>();
                settings.GetAsync(default!, default, default).ReturnsForAnyArgs(c => Fail<TenantSettingsVersion?>(c.Arg<CancellationToken>()));
                builder.WithServices(s => s.AddSingleton(settings));
                break;
            case "connection-source":
                var source = Substitute.For<IConnectionSource>();
                source.FindConnectionAsync(default!, default!, default).ReturnsForAnyArgs(c => Fail<ConnectionDefinition?>(c.Arg<CancellationToken>()));
                builder.WithServices(s => s.AddSingleton(source)).WithSetting("Tenancy:SettingsCacheExpiry", "00:00:00.001");
                break;
            case "quota":
                var quotas = Substitute.For<IQuotaStore>();
                quotas.GetUsageAsync(default!, default, default).ReturnsForAnyArgs(c => Fail<Storage.QuotaSnapshot>(c.Arg<CancellationToken>()));
                builder.WithServices(s => s.AddSingleton(quotas));
                break;
            case "secret":
                var secrets = Substitute.For<ISecretProvider>();
                secrets.GetAsync(default!, default, default).ReturnsForAnyArgs(c => Fail<SecretValue>(c.Arg<CancellationToken>()));
                builder.WithServices(s => s.AddSingleton(secrets)).WithSetting("Connections:scripted:Credential", "k");
                break;
            case "guard":
                var guard = Substitute.For<IEndpointGuard>();
                guard.CheckEndpointAsync(default!, default!, default).ReturnsForAnyArgs(c => Fail<EndpointVerdict>(c.Arg<CancellationToken>()));
                builder.WithServices(s => s.AddSingleton(guard)).WithTenantSettings("tenant-a", new TenantModelSettings
                {
                    Connections = new Dictionary<string, TenantConnection> { ["mine"] = new() { Provider = "scripted", Endpoint = new Uri("https://tenant.example/") } },
                });
                break;
            case "redactor":
                builder.WithSetting("Redaction:Outbound", "true").WithServices(s => s.AddSingleton<IRedactor>(new BrokenRedactor(hangs)));
                break;
            case "authorizer":
                var authorizer = Substitute.For<IGatewayAuthorizer>();
                authorizer.IsGrantedAsync(default!, default, default!, default, default).ReturnsForAnyArgs(c => Fail<bool>(c.Arg<CancellationToken>()));
                builder.WithServices(s => s.AddSingleton(authorizer));
                break;
            case "audit":
                var audit = Substitute.For<IGatewayAuditSink>();
                audit.WriteAsync(default!, default).ReturnsForAnyArgs(c => new ValueTask(Fail<int>(c.Arg<CancellationToken>()).AsTask()));
                builder.WithServices(s => s.AddSingleton(audit));
                break;
        }

        await using var host = await builder.BuildAsync();
        var model = check == "guard" ? "mine/chat-1" : "chat-1";
        var operation = check switch
        {
            "authorizer" => host.Administration.GetSettingsAsync(GatewayTestHost.Operator, "tenant-a", default).AsTask(),
            "audit" => host.Administration.UpdateQuotasAsync(GatewayTestHost.Operator, "tenant-a", new TenantQuotas { TokensPerDay = 5 }, default).AsTask(),
            _ => CallAsync(host, model),
        };
        var thrown = await Record.ExceptionAsync(() => Support.DriveAsync(host, operation));
        var expected = check switch { "guard" => GatewayErrorCodes.EndpointBlocked, "authorizer" => GatewayErrorCodes.Forbidden, _ => GatewayErrorCodes.GatewayUnavailable };
        thrown.Should().BeAssignableTo<ModelException>($"{check} {(hangs ? "timing out" : "throwing")} must refuse").Which.Code.Should().Be(expected);
        host.Provider.ChatClient("chat-1").Calls.Should().Be(0, "no refusal is recorded as a provider's failure, and nothing reached the provider");
    }

    private static async Task CallAsync(GatewayTestHost host, string model) => await (await host.Gateway.GetChatClientAsync(host.Request(model), default)).GetResponseAsync("x");

    private sealed class BrokenRedactor(bool hangs) : IRedactor
    {
        public string Redact(string text, RedactionContext context)
        {
            if (hangs)
            {
                Task.Delay(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult(); // longer than the 2 s timeout of the redactor
            }

            throw new InvalidOperationException("redactor is broken");
        }
    }
}

[Trait("Category", "Security")]
public sealed partial class EgressInventoryTests
{
    [Fact]
    public async Task The_hosts_connected_to_are_exactly_the_configured_providers()
    {
        var endpoint = new ConformanceEndpoint(new OpenAiWire());
        var transport = new FixedTransport(endpoint);
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true })
            .WithSetting("Connections:vendor:Provider", "openai").WithSetting("Connections:vendor:Endpoint", "https://models.internal.example/v1/")
            .WithSetting("Connections:vendor:Credential", "k").WithSetting("Secrets:k", "sk-egress-000000000000")
            .WithSetting("Catalogue:vendor/gpt-4o:Kind", "Chat")
            .WithGateway(g => g.AddModelProvider<Providers.OpenAI.OpenAIModelProvider>())
            .WithServices(s => s.AddSingleton<IGatewayTransportFactory>(transport)).Grant().BuildAsync();
        await (await host.Gateway.GetChatClientAsync(host.Request("vendor/gpt-4o"), default)).GetResponseAsync("x");
        await (await host.ChatAsync("chat-1")).GetResponseAsync("y");
        await host.Usage.SumAllTenantsAsync(GatewayTestHost.Operator, new UsageSumQuery(StoreFixtures.All, []), default);
        await host.Administration.CheckConnectionAsync(GatewayTestHost.Operator, "tenant-a", "vendor", default);
        transport.Endpoints.Select(e => e.Host).Distinct().Should().BeEquivalentTo(["models.internal.example", "scripted.invalid"],
            "the gateway connects to the configured providers and to nothing else: no telemetry of its own, no update check");
    }
}

[Trait("Category", "Security")]
public sealed class TenantClientIsolationTests
{
    [Fact]
    public async Task Clients_cache_entries_buckets_and_counters_of_two_tenants_never_meet()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true })
            .WithSetting("RateLimits:Connections:scripted:RequestsPerMinute", "100").BuildAsync();
        foreach (var tenant in new[] { "iso-a", "iso-b" })
        {
            await (await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Tenant = tenant }, default)).GetResponseAsync("x");
        }

        host.Provider.Creates.Should().Be(2, "two tenants on one connection and model hold two provider clients");
        host.Provider.Contexts.Select(c => c.Tenant).Should().BeEquivalentTo(["iso-a", "iso-b"]);
        host.Services.GetRequiredService<ModelClientCache>().Keys.Select(k => k.Tenant).Should().BeEquivalentTo(["iso-a", "iso-b"]);
        var registry = host.Services.GetRequiredService<RateLimiting.RateLimiterRegistry>();
        registry.Get("iso-a", "scripted", 100, null).Should().NotBeSameAs(registry.Get("iso-b", "scripted", 100, null));
        await host.FlushAsync();
        var quotas = host.Services.GetRequiredService<IQuotaStore>();
        (await quotas.GetUsageAsync("iso-a", host.Time.GetUtcNow(), default)).Used(QuotaKind.TokensPerDay).Should().Be(15);
        host.Services.GetRequiredService<ModelClientCache>().EvictTenant("iso-a");
        host.Services.GetRequiredService<ModelClientCache>().Keys.Select(k => k.Tenant).Should().Equal("iso-b");
    }
}
