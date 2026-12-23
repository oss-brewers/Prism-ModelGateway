using System.Reflection;
using Microsoft.Extensions.AI;
using Prism.Gateway.Hosting;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Abstractions.Tests;

[Trait("Category", "Unit")]
public sealed class ModelRequestTests
{
    [Theory]
    [InlineData("anthropic/claude-sonnet-5-5", "anthropic", "claude-sonnet-5-5")]
    [InlineData("local/library/llama3:8b", "local", "library/llama3:8b")]
    public void ModelRef_round_trips_through_text(string text, string connection, string model)
    {
        var reference = ModelRef.Parse(text);
        reference.Should().Be(new ModelRef(connection, model));
        reference.ToString().Should().Be(text);
    }

    [Theory]
    [InlineData("no-slash", "no slash")]
    [InlineData("/model", "connection part is empty")]
    [InlineData("connection/", "model part is empty")]
    [InlineData("", "empty")]
    public void A_reference_with_no_slash_or_an_empty_part_is_rejected_with_the_reason(string text, string reason)
    {
        var act = () => ModelRef.Parse(text);
        act.Should().Throw<FormatException>().WithMessage($"*{reason}*");
        ModelRef.TryParse(text, out _).Should().BeFalse();
    }

    [Fact]
    public void A_model_reference_converts_to_a_target()
    {
        ModelTarget target = new ModelRef("c", "m");
        target.Should().Be(new ModelTarget.Model(new ModelRef("c", "m")));
        target.ToString().Should().Be("c/m");
    }

    [Fact]
    public void The_lane_defaults_to_interactive()
    {
        new ModelUse("feature").Lane.Should().Be(ModelLane.Interactive);
        ModelRequest.For("c/m", "f").Use.Lane.Should().Be(ModelLane.Interactive);
    }

    [Fact]
    public void Tags_are_immutable_and_None_is_shared()
    {
        ModelCallTags.None.Should().BeSameAs(ModelCallTags.None);
        typeof(ModelCallTags).GetProperties().Where(p => p.SetMethod is not null)
            .Should().OnlyContain(p => p.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.Name == "IsExternalInit"));
        var tags = ModelCallTags.None with { RunId = "r" };
        ModelCallTags.None.RunId.Should().BeNull();
        tags.RunId.Should().Be("r");
    }

    [Fact]
    public void For_fills_the_default_tenant()
    {
        var request = ModelRequest.For("anthropic/claude", "quickstart");
        request.Tenant.Should().Be(GatewayTenants.Default);
        request.Use.Feature.Should().Be("quickstart");
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("$system", "reserved")]
    [InlineData("has space", "malformed")]
    public void A_malformed_tenant_is_refused(string tenant, string reason)
    {
        var act = () => GatewayTenants.Validate(tenant);
        act.Should().Throw<ArgumentException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void A_tenant_is_compared_exactly()
    {
        GatewayTenants.Check("Tenant-A").Should().BeNull();
        GatewayTenants.Check(" tenant").Should().NotBeNull();
    }

    [Fact]
    public void Tag_limits_are_checked()
    {
        new ModelCallTags { RunId = new string('x', 129) }.Validate().Should().Contain("RunId");
        new ModelCallTags { Extra = Enumerable.Range(0, 17).ToDictionary(i => $"k{i}", i => "v") }.Validate().Should().Contain("extra");
        new ModelCallTags { RunId = "run" }.Validate().Should().BeNull();
    }

    [Fact]
    public void A_secret_value_prints_as_a_mask_and_is_masked_once_revealed()
    {
        var secret = new SecretValue("sk-test-very-secret-value", "v1");
        secret.ToString().Should().Be("***");
        $"{secret}".Should().NotContain("very-secret");
        secret.Reveal();
        SecretMasker.Mask("error with sk-test-very-secret-value inside").Should().Be("error with *** inside");
    }

    [Fact]
    public void The_usage_is_read_from_a_response_an_update_and_embeddings()
    {
        var usage = new ModelCallUsage { Model = new ModelRef("c", "m"), Attempts = 1, Duration = TimeSpan.FromSeconds(1) };
        new ChatResponse { AdditionalProperties = new() { [GatewayKeys.Usage] = usage } }.GetGatewayUsage().Should().BeSameAs(usage);
        new ChatResponseUpdate { AdditionalProperties = new() { [GatewayKeys.Usage] = usage } }.GetGatewayUsage().Should().BeSameAs(usage);
        new GeneratedEmbeddings<Embedding<float>> { AdditionalProperties = new() { [GatewayKeys.Usage] = usage } }.GetGatewayUsage().Should().BeSameAs(usage);
        new ChatResponse().GetGatewayUsage().Should().BeNull();
    }
}

[Trait("Category", "Unit")]
public sealed class ErrorCatalogueTests
{
    private static readonly ModelRef M = new("c", "m");

    private static IEnumerable<ModelException> Samples() =>
    [
        new ModelAuthenticationException("x", M),
        new ModelThrottledException("x", M, TimeSpan.FromSeconds(2)),
        new ModelTimeoutException("x", M),
        new ModelUnavailableException("x", M),
        new ModelRequestException("x", M),
        new ModelResponseException("x", M),
        new ModelCapabilityException(M, ModelCapabilities.Tools),
        new ModelUnknownException(GatewayErrorCodes.ModelUnknown, "x", M),
        new ModelUnknownException(GatewayErrorCodes.ConnectionUnknown, "x"),
        new ModelUnknownException(GatewayErrorCodes.RouteUnknown, "x"),
        new ModelNotPermittedException("x", M),
        new QuotaExceededException(QuotaKind.TokensPerDay, 10, 11, DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1)),
        new EndpointBlockedException("c", "r"),
        new GatewayUnavailableException("x"),
        new GatewayForbiddenException("p"),
        new GatewayConfigurationException("x"),
        new GatewayConfigurationException("x", GatewayErrorCodes.SettingsVersionConflict),
        new GatewayConfigurationException("x", GatewayErrorCodes.SettingsExceedDeployment),
    ];

    [Fact]
    public void Every_code_is_unique() => GatewayErrorCodes.All.Should().OnlyHaveUniqueItems();

    [Fact]
    public void Every_exception_has_its_code_and_retryable_value()
    {
        var expected = new Dictionary<string, bool>
        {
            ["model.auth_failed"] = false, ["model.rate_limited"] = true, ["model.timeout"] = true, ["model.unavailable"] = true,
            ["model.bad_request"] = false, ["model.bad_response"] = false, ["model.capability_missing"] = false, ["model.unknown"] = false,
            ["model.not_permitted"] = false, ["quota.exceeded"] = true, ["endpoint.blocked"] = false, ["gateway.unavailable"] = true,
            ["gateway.forbidden"] = false, ["gateway.configuration"] = false,
        };
        foreach (var exception in Samples().Where(e => expected.ContainsKey(e.Code)))
        {
            exception.Retryable.Should().Be(expected[exception.Code], exception.Code);
        }

        typeof(ModelException).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(ModelException))).Should().HaveCount(14,
            "the error model has ModelException and its thirteen subclasses (design 01, section 7)");
    }

    [Fact]
    public void The_catalogue_matches_the_committed_snapshot()
    {
        var actual = Samples().Select(e => $"{e.Code}\t{e.GetType().Name}\tretryable={e.Retryable}").ToList();
        var committed = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Snapshots", "error-catalogue.txt")).Where(l => l.Length > 0).ToList();
        actual.Should().Equal(committed);
    }

    [Fact]
    public void No_code_is_removed_between_versions()
    {
        var committed = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Snapshots", "error-catalogue.txt")).Where(l => l.Length > 0).Select(l => l.Split('\t')[0]);
        GatewayErrorCodes.All.Should().Contain(committed);
        typeof(GatewayErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!).Should().BeEquivalentTo(GatewayErrorCodes.All);
    }

    [Fact]
    public void A_quota_refusal_names_the_quota_the_limit_the_use_and_the_reset()
    {
        var e = new QuotaExceededException(QuotaKind.CostPerMonth, 100m, 101.5m, new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(3));
        e.Message.Should().Contain("CostPerMonth").And.Contain("100").And.Contain("101.5").And.Contain("2027-02-01");
        e.RetryAfter.Should().Be(TimeSpan.FromDays(3));
    }

    [Fact]
    public void A_configuration_error_lists_every_error()
    {
        var e = new GatewayConfigurationException(["`A` is wrong. Fix A.", "`B` is wrong. Fix B."]);
        e.Errors.Should().HaveCount(2);
        e.Message.Should().Contain("2 errors").And.Contain("Fix A").And.Contain("Fix B");
    }

    [Fact]
    public void The_usage_record_names_the_tenant_and_counts_tokens_for_quotas()
    {
        var record = new UsageRecord
        {
            Id = "1", Tenant = "t", Kind = ModelKind.Chat, Connection = "c", Provider = "p", Model = "m", InputTokens = 10, OutputTokens = 5, CachedInputTokens = 4,
            Outcome = UsageOutcome.Succeeded, Attempts = 1, Duration = TimeSpan.Zero, OccurredAt = DateTimeOffset.UnixEpoch, Feature = "f", Lane = ModelLane.Interactive,
        };
        record.QuotaTokens.Should().Be(15);
    }
}
