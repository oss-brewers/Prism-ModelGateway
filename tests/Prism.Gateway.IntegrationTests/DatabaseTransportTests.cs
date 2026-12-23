using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Prism.Gateway.Testing;

namespace Prism.Gateway.IntegrationTests;

/// <summary>Threat T15 of the security review (finding F-6): a connection to PostgreSQL that does not ask for TLS with verification of the server is
/// refused at start-up unless <c>Prism:Gateway:Stores:PostgreSql:AllowInsecureTransport</c> is true (design 06, section 8), whether it comes from the
/// connection string or from an <see cref="NpgsqlDataSource"/> the host registers.</summary>
[Trait("Category", "Integration")]
public sealed class DatabaseTransportTests(PostgresFixture db)
{
    public static TheoryData<SslMode> Unverified => [SslMode.Disable, SslMode.Allow, SslMode.Prefer, SslMode.Require];

    public static TheoryData<SslMode> Verified => [SslMode.VerifyCA, SslMode.VerifyFull];

    [Theory]
    [MemberData(nameof(Unverified))]
    public async Task A_connection_string_without_verified_tls_is_refused_at_start_up_and_the_error_names_the_fix(SslMode mode)
    {
        await using var services = Services(Configured(mode), insecure: null);

        var refusal = (await FluentActions.Awaiting(() => ValidateAsync(services)).Should().ThrowAsync<OptionsValidationException>()).Which;

        refusal.Message.Should().Contain($"SSL Mode is {mode}").And.Contain("SSL Mode=VerifyFull").And.Contain("Prism:Gateway:Stores:PostgreSql:AllowInsecureTransport");
    }

    [Theory]
    [MemberData(nameof(Unverified))]
    public async Task A_data_source_the_host_registers_without_verified_tls_is_refused_the_same_way(SslMode mode)
    {
        await using var data = NpgsqlDataSource.Create(Configured(mode));
        await using var services = Services(connectionString: null, insecure: null, data);

        await FluentActions.Awaiting(() => ValidateAsync(services))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage("*NpgsqlDataSource that the host registered*SSL Mode=VerifyFull*");
    }

    [Theory]
    [MemberData(nameof(Verified))]
    public async Task A_connection_that_verifies_the_server_passes_the_check(SslMode mode)
    {
        await using var services = Services(Configured(mode), insecure: null);
        await ValidateAsync(services);

        await using var data = NpgsqlDataSource.Create(Configured(mode));
        await using var hosted = Services(connectionString: null, insecure: null, data);
        await ValidateAsync(hosted);
    }

    [Fact]
    public async Task The_switch_written_out_permits_a_plain_connection_and_false_does_not()
    {
        await using var allowed = Services(Configured(SslMode.Disable), insecure: "true");
        await ValidateAsync(allowed);

        await using var refused = Services(Configured(SslMode.Disable), insecure: "false");
        await FluentActions.Awaiting(() => ValidateAsync(refused)).Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public async Task A_host_that_starts_with_a_plain_connection_and_no_switch_refuses_before_it_reaches_the_database()
    {
        var start = () => GatewayTestHost.Create()
            .WithSetting("Stores:PostgreSql:ConnectionString", Configured(SslMode.Disable))
            .WithGateway(g => g.AddPostgreSqlStores())
            .BuildAsync();

        (await start.Should().ThrowAsync<OptionsValidationException>()).Which.Message.Should().Contain("SSL Mode=VerifyFull");
    }

    // What the host runs before it starts any service: the options' ValidateOnStart.
    private static async Task ValidateAsync(ServiceProvider services) => await services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(default);

    private string Configured(SslMode mode) => new NpgsqlConnectionStringBuilder(db.AppConnectionString) { SslMode = mode }.ConnectionString;

    private static ServiceProvider Services(string? connectionString, string? insecure, NpgsqlDataSource? hostSource = null)
    {
        var settings = new Dictionary<string, string?>();
        if (connectionString is not null)
        {
            settings["Prism:Gateway:Stores:PostgreSql:ConnectionString"] = connectionString;
        }

        if (insecure is not null)
        {
            settings["Prism:Gateway:Stores:PostgreSql:AllowInsecureTransport"] = insecure;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        if (hostSource is not null)
        {
            services.AddSingleton(hostSource);
        }

        services.AddPrismGateway(configuration).AddPostgreSqlStores();
        return services.BuildServiceProvider();
    }
}
