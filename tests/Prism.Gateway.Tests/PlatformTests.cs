using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Security;
using Prism.Gateway.Storage;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

[Trait("Category", "Unit")]
public sealed class BuildSmokeTests
{
    private static readonly Assembly Core = typeof(GatewayServiceCollectionExtensions).Assembly;

    [Fact]
    public void The_core_assembly_loads() => Core.GetName().Name.Should().Be("Prism.Gateway");

    [Fact]
    public void It_targets_net10() =>
        Core.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName.Should().Be(".NETCoreApp,Version=v10.0");

    [Fact]
    public void Its_informational_version_carries_a_commit() =>
        Core.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Should().MatchRegex(@"\+[0-9a-f]{7,}",
            "Source Link stamps the commit into the informational version");
}

[Trait("Category", "Unit")]
public sealed class OptionsValidationTests
{
    private static List<string> Validate(Dictionary<string, string?> settings, Action<PrismGatewayBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var builder = services.AddPrismGateway(configuration).AddModelProvider(new ScriptedModelProvider());
        configure?.Invoke(builder);
        using var provider = services.BuildServiceProvider();
        try
        {
            _ = provider.GetRequiredService<IOptions<PrismGatewayOptions>>().Value;
            return [];
        }
        catch (GatewayConfigurationException ex)
        {
            return ex.Errors.ToList();
        }
    }

    [Theory]
    [InlineData("Prism:Gateway:Retry:MaxAttempts", "0", "MaxAttempts", "from 1 to 10")]
    [InlineData("Prism:Gateway:Retry:MaxAttempts", "11", "MaxAttempts", "from 1 to 10")]
    [InlineData("Prism:Gateway:Retry:BaseDelay", "00:00:00", "BaseDelay", "greater than zero")]
    [InlineData("Prism:Gateway:Quotas:WarningShare", "1.5", "WarningShare", "at most 1")]
    [InlineData("Prism:Gateway:Usage:Capacity", "0", "Capacity", "at least 1")]
    [InlineData("Prism:Gateway:Currency", "DOLLARS", "Currency", "ISO 4217")]
    [InlineData("Prism:Gateway:Tenancy:MaxCachedClients", "0", "MaxCachedClients", "at least 1")]
    [InlineData("Prism:Gateway:Prices:scripted/chat-1:InputPerMillion", "-1", "InputPerMillion", "not negative")]
    [InlineData("Prism:Gateway:Routes:main:0", "not-a-reference", "Routes:main", "connection/model")]
    [InlineData("Prism:Gateway:Defaults:Chat", "nowhere", "Defaults:Chat", "neither a model reference nor a route")]
    [InlineData("Prism:Gateway:Catalogue:scripted/x:Capabilities:0", "Telepathy", "Capabilities", "Use names of")]
    public void Every_options_class_rejects_each_invalid_value_with_the_key_and_the_fix(string key, string value, string keyPart, string fixPart)
    {
        var errors = Validate(new() { [key] = value });
        errors.Should().Contain(e => e.Contains(keyPart, StringComparison.Ordinal) && e.Contains(fixPart, StringComparison.Ordinal));
    }

    [Fact]
    public void A_plain_text_endpoint_needs_the_connection_setting()
    {
        var errors = Validate(new() { ["Prism:Gateway:Connections:local:Provider"] = "scripted", ["Prism:Gateway:Connections:local:Endpoint"] = "http://localhost:11434" });
        errors.Should().ContainSingle(e => e.Contains("plain text") && e.Contains("Prism:Gateway:Connections:local:AllowInsecureTransport"));
        Validate(new()
        {
            ["Prism:Gateway:Connections:local:Provider"] = "scripted", ["Prism:Gateway:Connections:local:Endpoint"] = "http://localhost:11434",
            ["Prism:Gateway:Connections:local:AllowInsecureTransport"] = "true",
        }).Should().BeEmpty();
    }

    [Fact]
    public void Every_failure_is_reported_at_once()
    {
        var errors = Validate(new() { ["Prism:Gateway:Retry:MaxAttempts"] = "0", ["Prism:Gateway:Usage:Capacity"] = "0", ["Prism:Gateway:Currency"] = "X" });
        errors.Should().HaveCountGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void The_cross_checks_of_design_07()
    {
        Validate(new() { ["Prism:Gateway:Connections:c1:Provider"] = "nope" }).Should().Contain(e => e.Contains("not a registered provider"));
        Validate(new() { ["Prism:Gateway:Routes:r:0"] = "missing/model" }).Should().Contain(e => e.Contains("does not exist"));
        Validate(new() { ["Prism:Gateway:RateLimits:Connections:ghost:RequestsPerMinute"] = "5" }).Should().Contain(e => e.Contains("does not exist"));
        Validate(new() { ["Prism:Gateway:Retry:MaxDelay"] = "00:00:00.5" }).Should().Contain(e => e.Contains("less than BaseDelay"));
    }

    [Fact]
    public void Configuring_a_quota_with_no_store_fails_with_the_fix() =>
        Validate(new() { ["Prism:Gateway:Quotas:Defaults:TokensPerDay"] = "1000" }, b => b.WithoutStores())
            .Should().ContainSingle(e => e.Contains("no store") && e.Contains("Register a store, or remove the quota"));

    [Fact]
    public void A_valid_minimal_configuration_starts() => Validate([]).Should().BeEmpty();
}

[Trait("Category", "Component")]
public sealed class HostIntegrationTests
{
    [Fact]
    public async Task AddPrismGateway_in_a_generic_host_resolves_every_public_service()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddPrismGateway(builder.Configuration).AddModelProvider(new ScriptedModelProvider());
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        foreach (var type in new[] { typeof(IModelGateway), typeof(IModelCatalogue), typeof(IUsageReader), typeof(IGatewayAdministration), typeof(IUsageRecorder),
                     typeof(IUsageLedger), typeof(IQuotaStore), typeof(ITenantSettingsStore), typeof(ISecretProvider), typeof(IGatewayAuthorizer), typeof(IEndpointGuard) })
        {
            host.Services.GetService(type).Should().NotBeNull(type.Name);
        }

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void A_service_the_host_registered_first_is_kept()
    {
        var services = new ServiceCollection();
        var mine = new RecordingSecrets();
        services.AddSingleton<ISecretProvider>(mine);
        services.AddPrismGateway();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISecretProvider>().Should().BeSameAs(mine);
    }

    [Fact]
    public async Task Logs_go_through_ILogger()
    {
        var logs = new ListLoggerProvider();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddPrismGateway(builder.Configuration).AddModelProvider(new ScriptedModelProvider());
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
        logs.Categories.Should().Contain(c => c.StartsWith("Prism.Gateway", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_host_starts_with_no_configuration_section_at_all()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddPrismGateway();
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_invalid_configuration_fails_start_up_with_every_error_listed()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Prism:Gateway:Retry:MaxAttempts"] = "0", ["Prism:Gateway:Currency"] = "X" });
        builder.Services.AddPrismGateway(builder.Configuration);
        using var host = builder.Build();
        var act = () => host.StartAsync(TestContext.Current.CancellationToken);
        (await act.Should().ThrowAsync<GatewayConfigurationException>()).Which.Errors.Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task The_development_authoriser_is_refused_outside_development()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        builder.Services.AddPrismGateway().AuthorizeAllForDevelopment();
        using var host = builder.Build();
        await host.Invoking(h => h.StartAsync(TestContext.Current.CancellationToken)).Should().ThrowAsync<GatewayConfigurationException>().WithMessage("*Development*");
    }

    private sealed class RecordingSecrets : ISecretProvider
    {
        public ValueTask<SecretValue> GetAsync(SecretReference reference, string? tenant, CancellationToken ct) => ValueTask.FromResult(new SecretValue("x"));
    }

    internal sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<string> Categories { get; } = [];
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName)
        {
            lock (Categories)
            {
                Categories.Add(categoryName);
            }

            return new ListLogger(this);
        }

        public void Dispose()
        {
        }

        private sealed class ListLogger(ListLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Messages)
                {
                    owner.Messages.Add(formatter(state, exception) + (exception is null ? string.Empty : " | " + exception.Message));
                }
            }
        }
    }
}

[Trait("Category", "Component")]
public sealed class SharedRegistrationTests
{
    [Fact]
    public void A_second_AddPrismGateway_adds_no_service_and_returns_the_same_builder()
    {
        var services = new ServiceCollection();
        var first = services.AddPrismGateway();
        var count = services.Count;
        var second = services.AddPrismGateway();
        second.Should().BeSameAs(first);
        services.Count.Should().Be(count);
    }

    [Fact]
    public void Two_products_in_one_process_see_one_gateway_one_set_of_connections_and_one_recorder()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPrismGateway().AddModelProvider(new ScriptedModelProvider()); // product A
        services.AddPrismGateway();                                              // product B
        using var provider = services.BuildServiceProvider();
        provider.GetServices<IModelGateway>().Should().ContainSingle();
        provider.GetServices<IUsageRecorder>().Should().ContainSingle();
        provider.GetServices<Connections.DeploymentConnections>().Should().ContainSingle();
    }

    [Fact]
    public void A_second_different_registration_of_a_host_interface_is_refused_with_the_two_types_named()
    {
        var builder = new ServiceCollection().AddPrismGateway();
        builder.UseAuthorizer<DenyAllAuthorizer>();
        builder.UseAuthorizer<DenyAllAuthorizer>(); // the same type is accepted again
        var act = () => builder.UseAuthorizer<DevelopmentAuthorizer>();
        act.Should().Throw<GatewayConfigurationException>().WithMessage("*DenyAllAuthorizer*DevelopmentAuthorizer*");
    }
}
