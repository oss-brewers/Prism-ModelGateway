using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Providers;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

/// <summary>A host connection source for the tests.</summary>
internal sealed class TestConnectionSource : IConnectionSource
{
    public Dictionary<string, ConnectionDefinition> Connections { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<ModelDescriptor>> Models { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<ModelRef>> Routes { get; } = new(StringComparer.Ordinal);
    public Dictionary<ModelKind, ModelRef> Defaults { get; } = [];
    public int Reads;
    public Exception? Failure { get; set; }

    public ValueTask<ConnectionDefinition?> FindConnectionAsync(string tenant, string name, CancellationToken ct) => Answer(Connections.GetValueOrDefault(name));
    public ValueTask<IReadOnlyList<ConnectionDefinition>> ListConnectionsAsync(string tenant, CancellationToken ct) => Answer<IReadOnlyList<ConnectionDefinition>>(Connections.Values.ToList())!;
    public ValueTask<IReadOnlyList<ModelDescriptor>> ListModelsAsync(string tenant, string connection, CancellationToken ct) => Answer<IReadOnlyList<ModelDescriptor>>(Models.GetValueOrDefault(connection) ?? [])!;
    public ValueTask<IReadOnlyList<ModelRef>?> FindRouteAsync(string tenant, string name, CancellationToken ct) => Answer<IReadOnlyList<ModelRef>?>(Routes.GetValueOrDefault(name));
    public ValueTask<ModelRef?> FindDefaultAsync(string tenant, ModelKind kind, CancellationToken ct) => Answer<ModelRef?>(Defaults.TryGetValue(kind, out var d) ? d : null);

    private ValueTask<T?> Answer<T>(T? value)
    {
        Interlocked.Increment(ref Reads);
        return Failure is not null ? throw Failure : ValueTask.FromResult(value);
    }
}

[Trait("Category", "Unit")]
public sealed class ConnectionDefinitionTests
{
    [Fact]
    public async Task A_connection_binds_from_configuration_with_each_key()
    {
        await using var host = await GatewayTestHost.Create()
            .WithSetting("Connections:second:Provider", "scripted")
            .WithSetting("Connections:second:Endpoint", "https://other.example/")
            .WithSetting("Connections:second:Credential", "second-key")
            .WithSetting("Connections:second:Retry:MaxAttempts", "2")
            .WithSetting("Connections:second:Parameters:Temperature", "0.3")
            .WithSetting("Secrets:second-key", "sk-second-0123456789")
            .WithModel("chat-1", ScriptedResponse.WithText("ok")).BuildAsync();
        var connection = host.Services.GetRequiredService<Connections.DeploymentConnections>().Find("second")!;
        connection.Provider.Should().Be("scripted");
        connection.Endpoint.Should().Be(new Uri("https://other.example/"));
        connection.Credential.Should().Be(new SecretReference("second-key"));
        connection.Retry!.MaxAttempts.Should().Be(2);
        connection.Parameters!.Temperature.Should().Be(0.3f);
    }

    [Fact]
    public async Task The_provider_defaults_to_the_connections_name()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Connections:scripted:Endpoint", "https://x.example/").BuildAsync();
        host.Services.GetRequiredService<Connections.DeploymentConnections>().Find("scripted")!.Provider.Should().Be("scripted");
    }

    [Fact]
    public async Task Two_connections_to_one_provider_differ_in_endpoint_and_credential()
    {
        await using var host = await GatewayTestHost.Create()
            .WithSetting("Connections:one:Provider", "scripted").WithSetting("Connections:one:Endpoint", "https://one.example/").WithSetting("Connections:one:Credential", "k1")
            .WithSetting("Connections:two:Provider", "scripted").WithSetting("Connections:two:Endpoint", "https://two.example/").WithSetting("Connections:two:Credential", "k2")
            .WithSetting("Secrets:k1", "secret-number-one").WithSetting("Secrets:k2", "secret-number-two")
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        await (await host.Gateway.GetChatClientAsync(host.Request("one/chat-1"), default)).GetResponseAsync("a");
        await (await host.Gateway.GetChatClientAsync(host.Request("two/chat-1"), default)).GetResponseAsync("b");
        host.Provider.Contexts.Select(c => (c.Endpoint.Host, c.Credential!.Reveal())).Should().BeEquivalentTo([("one.example", "secret-number-one"), ("two.example", "secret-number-two")]);
    }

    [Fact]
    public void A_model_reference_names_a_connection_not_a_vendor() => ModelRef.Parse("eu-anthropic/claude").Connection.Should().Be("eu-anthropic");
}

[Trait("Category", "Unit")]
public sealed class ConnectionPrecedenceTests
{
    [Fact]
    public async Task A_tenants_connection_wins_over_the_hosts_and_the_deployments()
    {
        var source = new TestConnectionSource();
        source.Connections["scripted"] = new ConnectionDefinition { Name = "scripted", Provider = "scripted", Endpoint = new Uri("https://host.example/"), Version = "h1" };
        await using var host = await GatewayTestHost.Create()
            .WithServices(s => s.AddSingleton<IConnectionSource>(source))
            .WithTenantSettings("tenant-a", new TenantModelSettings
            {
                Connections = new Dictionary<string, TenantConnection> { ["scripted"] = new() { Provider = "scripted", Credential = new SecretReference("own") } },
            })
            .WithSetting("Secrets:Tenants:tenant-a:own", "tenant-a-own-secret")
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        host.Provider.Contexts.Single().Credential!.Reveal().Should().Be("tenant-a-own-secret");
        host.Provider.Contexts.Single().Endpoint.Host.Should().Be("scripted.invalid", "the tenant's own connection uses the provider's default endpoint");
    }

    [Fact]
    public async Task An_overlay_keeps_the_deployments_endpoint_and_settings_and_takes_the_tenants_credential()
    {
        await using var host = await GatewayTestHost.Create()
            .WithSetting("Connections:scripted:Endpoint", "https://deployment.example/")
            .WithSetting("Connections:scripted:Credential", "deployment-key")
            .WithSetting("Secrets:deployment-key", "deployment-secret-value")
            .WithSetting("Secrets:Tenants:tenant-a:mine", "tenant-secret-value")
            .WithTenantSettings("tenant-a", new TenantModelSettings
            {
                Connections = new Dictionary<string, TenantConnection> { ["scripted"] = new() { Credential = new SecretReference("mine") } },
            })
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("x");
        await (await host.Gateway.GetChatClientAsync(host.Request("chat-1") with { Tenant = "tenant-b" }, default)).GetResponseAsync("y");
        var contexts = host.Provider.Contexts;
        contexts.Should().HaveCount(2);
        contexts.Should().OnlyContain(c => c.Endpoint.Host == "deployment.example");
        contexts.Single(c => c.Tenant == "tenant-a").Credential!.Reveal().Should().Be("tenant-secret-value");
        contexts.Single(c => c.Tenant == "tenant-b").Credential!.Reveal().Should().Be("deployment-secret-value");
    }

    [Fact]
    public async Task A_tenants_own_endpoint_is_refused_when_tenant_connections_are_off()
    {
        await using var host = await GatewayTestHost.Create()
            .WithSetting("Tenancy:AllowTenantConnections", "false")
            .WithTenantSettings("tenant-a", new TenantModelSettings
            {
                Connections = new Dictionary<string, TenantConnection> { ["mine"] = new() { Provider = "scripted", Endpoint = new Uri("https://tenant.example/") } },
            })
            .WithModel("chat-1", ScriptedResponse.WithText("ok")).BuildAsync();
        var act = async () => await host.Gateway.GetChatClientAsync(host.Request("mine/chat-1"), default);
        (await act.Should().ThrowAsync<ModelUnknownException>()).Which.Code.Should().Be(GatewayErrorCodes.ConnectionUnknown);
    }

    [Fact]
    public async Task An_unknown_name_is_connection_unknown()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        var act = async () => await host.Gateway.GetChatClientAsync(host.Request("ghost/chat-1"), default);
        (await act.Should().ThrowAsync<ModelUnknownException>()).Which.Code.Should().Be("connection.unknown");
    }
}

[Trait("Category", "Component")]
public sealed class ConnectionSourceTests
{
    private static async Task<(GatewayTestHost Host, TestConnectionSource Source)> HostWithSource()
    {
        var source = new TestConnectionSource();
        source.Connections["workspace"] = new ConnectionDefinition { Name = "workspace", Provider = "scripted", Version = "v1" };
        source.Models["workspace"] = [new ModelDescriptor(new ModelRef("workspace", "chat-1"), ModelKind.Chat, ModelCapabilities.Streaming)];
        source.Routes["main"] = [new ModelRef("workspace", "chat-1")];
        source.Defaults[ModelKind.Chat] = new ModelRef("workspace", "chat-1");
        var host = await GatewayTestHost.Create().WithServices(s => s.AddSingleton<IConnectionSource>(source))
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true }).BuildAsync();
        return (host, source);
    }

    [Fact]
    public async Task A_hosts_source_supplies_connections_models_a_route_and_a_default()
    {
        var (host, _) = await HostWithSource();
        await using var _host = host;
        foreach (var target in new ModelTarget[] { new ModelRef("workspace", "chat-1"), new ModelTarget.Route("main"), new ModelTarget.Default(ModelKind.Chat) })
        {
            var chat = await host.Gateway.GetChatClientAsync(host.Request("x") with { Target = target }, default);
            (await chat.GetResponseAsync("hi")).GetGatewayUsage()!.Model.Should().Be(new ModelRef("workspace", "chat-1"));
        }
    }

    [Fact]
    public async Task Its_answers_are_cached_for_the_settings_expiry()
    {
        var (host, source) = await HostWithSource();
        await using var _host = host;
        await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("workspace", "chat-1"), default);
        var reads = source.Reads;
        await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("workspace", "chat-1"), default);
        source.Reads.Should().Be(reads);
        host.Time.Advance(TimeSpan.FromSeconds(31));
        await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("workspace", "chat-1"), default);
        source.Reads.Should().BeGreaterThan(reads);
    }

    [Fact]
    public async Task A_changed_version_is_seen_as_a_new_connection()
    {
        var (host, source) = await HostWithSource();
        await using var _host = host;
        await (await host.Gateway.GetChatClientAsync(host.Request("workspace/chat-1"), default)).GetResponseAsync("a");
        source.Connections["workspace"] = source.Connections["workspace"] with { Version = "v2" };
        host.Time.Advance(TimeSpan.FromSeconds(31));
        await (await host.Gateway.GetChatClientAsync(host.Request("workspace/chat-1"), default)).GetResponseAsync("b");
        host.Provider.Creates.Should().Be(2);
        host.Services.GetRequiredService<ModelClientCache>().Keys.Should().ContainSingle(k => k.ConnectionVersion == "v2");
    }

    [Fact]
    public async Task A_source_that_throws_refuses_the_request_with_gateway_unavailable()
    {
        var (host, source) = await HostWithSource();
        await using var _host = host;
        source.Failure = new InvalidOperationException("the workspace table is locked");
        var act = async () => await host.Gateway.GetChatClientAsync(host.Request("workspace/chat-1"), default);
        (await act.Should().ThrowAsync<GatewayUnavailableException>()).Which.Code.Should().Be("gateway.unavailable");
    }
}

[Trait("Category", "Unit")]
public sealed class ModelDescriptorTests
{
    [Fact]
    public void A_descriptor_carries_kind_capabilities_context_window_output_limit_dimensions_and_tokenizer()
    {
        var d = new ModelDescriptor(new ModelRef("c", "m"), ModelKind.Embedding, ModelCapabilities.None, 8192, 0, 1536, "cl100k_base");
        (d.Kind, d.ContextWindow, d.EmbeddingDimensions, d.TokenizerId).Should().Be((ModelKind.Embedding, 8192, 1536, "cl100k_base"));
    }

    [Fact]
    public async Task Capabilities_bind_from_their_names()
    {
        await using var host = await GatewayTestHost.Create()
            .WithSetting("Catalogue:scripted/tuned:Kind", "Chat")
            .WithSetting("Catalogue:scripted/tuned:Capabilities:0", "Tools")
            .WithSetting("Catalogue:scripted/tuned:Capabilities:1", "streaming")
            .WithSetting("Catalogue:scripted/tuned:ContextWindow", "32000").BuildAsync();
        var d = await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("scripted", "tuned"), default);
        d.Capabilities.Should().Be(ModelCapabilities.Tools | ModelCapabilities.Streaming);
        d.ContextWindow.Should().Be(32000);
    }

    [Fact]
    public async Task An_invalid_entry_fails_validation_with_its_key()
    {
        var act = async () => await GatewayTestHost.Create().WithSetting("Catalogue:scripted/tuned:ContextWindow", "0").BuildAsync();
        (await act.Should().ThrowAsync<GatewayConfigurationException>()).Which.Message.Should().Contain("Catalogue:scripted/tuned");
    }
}

[Trait("Category", "Unit")]
public sealed class CatalogueSourcesTests
{
    [Fact]
    public async Task Each_source_alone_and_the_operators_entry_wins_field_by_field()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddChatModel("chat-1", contextWindow: 1000))
            .WithSetting("Catalogue:scripted/chat-1:ContextWindow", "2000").BuildAsync();
        var d = await host.Catalogue.DescribeAsync("tenant-a", TestSupport.Chat1, default);
        d.ContextWindow.Should().Be(2000, "the operator's correction wins");
        d.Capabilities.Should().HaveFlag(ModelCapabilities.Tools, "fields the operator leaves out come from the shipped table");
    }

    [Fact]
    public void A_shipped_table_matches_by_exact_name_and_by_the_name_without_its_date_suffix()
    {
        var table = new[] { new ModelDescriptor(new ModelRef("a", "claude-sonnet-4"), ModelKind.Chat, ModelCapabilities.Tools) };
        Catalogue.DescriptorMerger.FindInTable(table, "claude-sonnet-4").Should().NotBeNull();
        Catalogue.DescriptorMerger.FindInTable(table, "claude-sonnet-4-20250514").Should().NotBeNull();
        Catalogue.DescriptorMerger.FindInTable(table, "claude-sonnet-4-2025-05-14").Should().NotBeNull();
        Catalogue.DescriptorMerger.FindInTable(table, "claude-opus-4").Should().BeNull();
    }

    [Fact]
    public async Task A_model_with_no_source_is_model_unknown()
    {
        await using var host = await GatewayTestHost.Create().BuildAsync();
        var act = async () => await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("scripted", "never-heard-of"), default);
        (await act.Should().ThrowAsync<ModelUnknownException>()).Which.Code.Should().Be("model.unknown");
    }

    [Fact]
    public async Task The_providers_own_description_is_a_source()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.OwnDescriptions["described"] =
            new ModelDescriptor(new ModelRef("x", "described"), ModelKind.Chat, ModelCapabilities.Streaming, 4096)).BuildAsync();
        (await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("scripted", "described"), default)).ContextWindow.Should().Be(4096);
    }
}

[Trait("Category", "Component")]
public sealed class CatalogueTests
{
    [Fact]
    public async Task DescribeAsync_before_any_call()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        (await host.Catalogue.DescribeAsync("tenant-a", TestSupport.Chat1, default)).Kind.Should().Be(ModelKind.Chat);
        host.Provider.Creates.Should().Be(0, "describing a model builds no client");
    }

    [Fact]
    public async Task ListModelsAsync_returns_only_what_the_tenant_is_permitted_and_unknown_equals_not_permitted()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddChatModel("chat-1"); p.AddChatModel("chat-2"); })
            .WithTenantSettings("tenant-a", new TenantModelSettings { PermittedModels = ["scripted/chat-1"] }).BuildAsync();
        (await host.Catalogue.ListModelsAsync("tenant-a", "scripted", default)).Select(m => m.Reference.Model).Should().Equal("chat-1");
        (await host.Catalogue.ListModelsAsync("tenant-b", "scripted", default)).Select(m => m.Reference.Model).Should().Equal("chat-1", "chat-2");
        var notPermitted = await Record.ExceptionAsync(async () => await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("scripted", "chat-2"), default));
        var unknown = await Record.ExceptionAsync(async () => await host.Catalogue.DescribeAsync("tenant-a", new ModelRef("scripted", "nope"), default));
        notPermitted!.GetType().Should().Be(unknown!.GetType());
        ((ModelException)notPermitted).Code.Should().Be(((ModelException)unknown).Code);
    }

    [Fact]
    public async Task A_providers_description_is_asked_for_once_in_ten_minutes()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.OwnDescriptions["d"] = new ModelDescriptor(new ModelRef("x", "d"), ModelKind.Chat, ModelCapabilities.None)).BuildAsync();
        var model = new ModelRef("scripted", "d");
        await host.Catalogue.DescribeAsync("tenant-a", model, default);
        await host.Catalogue.DescribeAsync("tenant-a", model, default);
        host.Provider.DescribeCalls.Should().Be(1);
        host.Time.Advance(TimeSpan.FromMinutes(11));
        await host.Catalogue.DescribeAsync("tenant-a", model, default);
        host.Provider.DescribeCalls.Should().Be(2);
    }

    [Fact]
    public async Task ResolveAsync_throws_what_a_request_for_a_client_would_throw()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        (await host.Catalogue.ResolveAsync("tenant-a", new ModelTarget.Model(TestSupport.Chat1), [], default)).Models.Should().ContainSingle();
        await host.Invoking(h => h.Catalogue.ResolveAsync("tenant-a", new ModelTarget.Route("none"), [], default).AsTask())
            .Should().ThrowAsync<ModelUnknownException>().Where(e => e.Code == "route.unknown");
    }
}

[Trait("Category", "Component")]
public sealed class ModelGatewayResolutionTests
{
    [Theory]
    [InlineData("scripted/missing", "model.unknown")]
    [InlineData("ghost/chat-1", "connection.unknown")]
    public async Task Each_refusal_with_its_code_is_thrown_from_the_request_and_before_any_provider_call(string model, string code)
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        var act = async () => await host.Gateway.GetChatClientAsync(host.Request(model), default);
        (await act.Should().ThrowAsync<ModelException>()).Which.Code.Should().Be(code);
        host.Provider.Creates.Should().Be(0);
    }

    [Fact]
    public async Task A_model_the_tenant_may_not_use_is_not_permitted()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddChatModel("chat-1"); p.AddChatModel("chat-2"); })
            .WithTenantSettings("tenant-a", new TenantModelSettings { PermittedModels = ["scripted/chat-1"] }).BuildAsync();
        (await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("chat-2"), default).AsTask()).Should().ThrowAsync<ModelNotPermittedException>())
            .Which.Code.Should().Be("model.not_permitted");
    }

    [Fact]
    public async Task A_missing_required_capability_is_refused_when_the_client_is_asked_for()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => p.AddChatModel("plain", capabilities: ModelCapabilities.None)).BuildAsync();
        var act = async () => await host.Gateway.GetChatClientAsync(host.Request("plain") with { Requires = ModelCapabilities.Tools }, default);
        (await act.Should().ThrowAsync<ModelCapabilityException>()).Which.Capability.Should().Be(ModelCapabilities.Tools);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad tenant")]
    public async Task An_empty_or_malformed_tenant_is_refused(string tenant)
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("chat-1") with { Tenant = tenant }, default).AsTask()).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task An_empty_feature_is_refused()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1").BuildAsync();
        await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("chat-1") with { Use = new ModelUse(" ") }, default).AsTask())
            .Should().ThrowAsync<ArgumentException>().WithMessage("*feature*");
    }

    [Fact]
    public async Task The_three_kinds_follow_the_same_steps()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddEmbeddingModel("embed-1", 8); p.AddRerankModel("rerank-1"); }).BuildAsync();
        (await host.Gateway.GetEmbeddingGeneratorAsync(host.Request("embed-1"), default)).Should().NotBeNull();
        (await host.Gateway.GetRerankerAsync(host.Request("rerank-1"), default)).Should().NotBeNull();
        await host.Invoking(h => h.Gateway.GetEmbeddingGeneratorAsync(h.Request("missing"), default).AsTask()).Should().ThrowAsync<ModelUnknownException>();
        await host.Invoking(h => h.Gateway.GetRerankerAsync(h.Request("missing"), default).AsTask()).Should().ThrowAsync<ModelUnknownException>();
    }

    [Fact]
    public async Task A_second_request_for_the_same_target_performs_no_lookup_beyond_the_caches()
    {
        var source = new TestConnectionSource();
        await using var host = await GatewayTestHost.Create().WithServices(s => s.AddSingleton<IConnectionSource>(source)).WithModel("chat-1").BuildAsync();
        await host.ChatAsync("chat-1");
        var reads = source.Reads;
        await host.ChatAsync("chat-1");
        source.Reads.Should().Be(reads);
        host.Provider.Creates.Should().Be(1);
    }

    [Fact]
    public async Task A_single_tenant_host_needs_no_tenancy_code_and_refuses_another_tenant()
    {
        await using var host = await GatewayTestHost.Create().WithSetting("Tenancy:Mode", "SingleTenant").WithModel("chat-1", ScriptedResponse.WithText("ok")).BuildAsync();
        var chat = await host.Gateway.GetChatClientAsync(ModelRequest.For("scripted/chat-1", "quickstart"), default);
        (await chat.GetResponseAsync("hello")).Text.Should().Be("ok");
        await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("chat-1"), default).AsTask()).Should().ThrowAsync<ArgumentException>().WithMessage("*single-tenant*");
    }
}

[Trait("Category", "Unit")]
public sealed class RouteResolutionTests
{
    private static GatewayTestHost.Builder Base() => GatewayTestHost.Create().WithModels(p =>
    {
        foreach (var name in new[] { "a", "b", "c", "d", "e", "f" })
        {
            p.AddChatModel(name, new ScriptedChatClient(new ScriptedResponse { Text = name, Repeat = true }));
        }

        p.AddEmbeddingModel("embed-1", 8);
    });

    private static async Task<IReadOnlyList<string>> Route(GatewayTestHost host, ModelTarget target, params string[] fallbacks) =>
        (await host.Catalogue.ResolveAsync(host.Tenant, target, fallbacks.Select(f => new ModelRef("scripted", f)).ToList(), default)).Models.Select(m => m.Reference.Model).ToList();

    [Fact]
    public async Task A_route_of_the_tenant_the_host_and_the_deployment_in_that_order()
    {
        var source = new TestConnectionSource();
        source.Routes["main"] = [new ModelRef("scripted", "b")];
        await using var host = await Base().WithServices(s => s.AddSingleton<IConnectionSource>(source))
            .WithSetting("Routes:main:0", "scripted/c")
            .WithTenantSettings("tenant-a", new TenantModelSettings { Routes = new Dictionary<string, IReadOnlyList<ModelRef>> { ["main"] = [new ModelRef("scripted", "a")] } }).BuildAsync();
        (await Route(host, new ModelTarget.Route("main"))).Should().Equal("a");
        (await host.Catalogue.ResolveAsync("tenant-b", new ModelTarget.Route("main"), [], default)).Models.Single().Reference.Model.Should().Be("b");
        source.Routes.Clear();
        host.Services.GetRequiredService<Connections.HostSourceCache>().Invalidate("tenant-c");
        (await host.Catalogue.ResolveAsync("tenant-c", new ModelTarget.Route("main"), [], default)).Models.Single().Reference.Model.Should().Be("c");
    }

    [Fact]
    public async Task Request_fallbacks_are_appended_in_order_and_a_duplicate_keeps_its_first_position()
    {
        await using var host = await Base().WithSetting("Routes:main:0", "scripted/a").WithSetting("Routes:main:1", "scripted/b").BuildAsync();
        (await Route(host, new ModelTarget.Route("main"), "c", "a", "d")).Should().Equal("a", "b", "c", "d");
    }

    [Fact]
    public async Task Mixed_kinds_and_more_than_five_models_are_invalid_configuration()
    {
        await using (var host = await Base().WithSetting("Routes:mixed:0", "scripted/a").WithSetting("Routes:mixed:1", "scripted/embed-1").BuildAsync())
        {
            await host.Invoking(h => Route(h, new ModelTarget.Route("mixed"))).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*mixes kinds*");
        }

        var tooLong = Base();
        for (var i = 0; i < 6; i++)
        {
            tooLong.WithSetting($"Routes:long:{i}", $"scripted/{(char)('a' + i)}");
        }

        await tooLong.Invoking(b => b.BuildAsync()).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*at most 5*");
    }

    [Fact]
    public async Task A_nested_route_is_invalid_configuration() =>
        await Base().WithSetting("Routes:inner:0", "scripted/a").WithSetting("Routes:outer:0", "inner")
            .Invoking(b => b.BuildAsync()).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*not routes*");

    [Fact]
    public async Task A_fallback_that_is_not_permitted_refuses_the_request()
    {
        await using var host = await Base().WithTenantSettings("tenant-a", new TenantModelSettings { PermittedModels = ["scripted/a"] }).BuildAsync();
        await host.Invoking(h => h.Gateway.GetChatClientAsync(h.Request("a") with { Fallbacks = [new ModelRef("scripted", "b")] }, default).AsTask())
            .Should().ThrowAsync<ModelNotPermittedException>();
    }

    [Fact]
    public async Task An_unknown_route_is_route_unknown()
    {
        await using var host = await Base().BuildAsync();
        (await host.Invoking(h => Route(h, new ModelTarget.Route("nope"))).Should().ThrowAsync<ModelUnknownException>()).Which.Code.Should().Be("route.unknown");
    }
}

[Trait("Category", "Unit")]
public sealed class DefaultModelTests
{
    [Fact]
    public async Task A_default_for_each_kind_from_each_source()
    {
        var source = new TestConnectionSource();
        source.Defaults[ModelKind.Embedding] = new ModelRef("scripted", "embed-host");
        await using var host = await GatewayTestHost.Create().WithModels(p =>
            {
                p.AddChatModel("chat-config");
                p.AddChatModel("chat-tenant");
                p.AddEmbeddingModel("embed-host", 8);
                p.AddRerankModel("rerank-config");
            })
            .WithServices(s => s.AddSingleton<IConnectionSource>(source))
            .WithSetting("Defaults:Chat", "scripted/chat-config")
            .WithSetting("Defaults:Rerank", "scripted/rerank-config")
            .WithTenantSettings("tenant-a", new TenantModelSettings { Defaults = new Dictionary<ModelKind, ModelRef> { [ModelKind.Chat] = new("scripted", "chat-tenant") } }).BuildAsync();
        async Task<string> Default(string tenant, ModelKind kind) => (await host.Catalogue.ResolveAsync(tenant, new ModelTarget.Default(kind), [], default)).Models.Single().Reference.Model;
        (await Default("tenant-a", ModelKind.Chat)).Should().Be("chat-tenant");
        (await Default("tenant-b", ModelKind.Chat)).Should().Be("chat-config");
        (await Default("tenant-b", ModelKind.Embedding)).Should().Be("embed-host");
        (await Default("tenant-b", ModelKind.Rerank)).Should().Be("rerank-config");
    }

    [Fact]
    public async Task A_default_that_names_a_route()
    {
        await using var host = await GatewayTestHost.Create().WithModels(p => { p.AddChatModel("a"); p.AddChatModel("b"); })
            .WithSetting("Routes:main:0", "scripted/a").WithSetting("Routes:main:1", "scripted/b").WithSetting("Defaults:Chat", "main").BuildAsync();
        (await host.Catalogue.ResolveAsync("t", new ModelTarget.Default(ModelKind.Chat), [], default)).Models.Should().HaveCount(2);
    }

    [Fact]
    public async Task No_default_is_model_unknown_with_a_message_that_names_the_kind()
    {
        await using var host = await GatewayTestHost.Create().BuildAsync();
        (await host.Invoking(h => h.Catalogue.ResolveAsync("t", new ModelTarget.Default(ModelKind.Embedding), [], default).AsTask())
            .Should().ThrowAsync<ModelUnknownException>()).Which.Message.Should().Contain("Embedding");
    }
}
