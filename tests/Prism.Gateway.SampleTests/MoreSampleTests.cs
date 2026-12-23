using System.Diagnostics;

namespace Prism.Gateway.SampleTests;

/// <summary>WP-6.7: each sample builds with the tests and runs with the scripted model, and shows what its README says it shows.</summary>
[Trait("Category", "Samples")]
public sealed class MoreSampleTests
{
    [Fact]
    public async Task The_multi_tenant_sample_shows_a_permitted_list_a_rate_limit_and_a_quota_per_tenant()
    {
        var output = await RunAsync("MultiTenant");
        output.Should().Contain("acme    vendor/fast   ok: A quick answer.")
            .And.Contain("acme    vendor/smart  refused: model.not_permitted")
            .And.Contain("acme    vendor/fast   refused: model.rate_limited")
            .And.Contain("globex  vendor/smart  ok: A considered answer.")
            .And.Contain("globex  vendor/fast   refused: quota.exceeded");
    }

    [Fact]
    public async Task The_usage_report_sample_sums_cost_by_model_and_feature_and_its_sink_sees_every_record()
    {
        var output = await RunAsync("UsageReport");
        output.Should().Contain("smart         support.summary      2     8000     2000 0.054000 USD")
            .And.Contain("total                              6    12800     3200 0.058200 USD")
            .And.Contain("The sink saw 6 records.");
    }

    [Fact]
    public async Task The_over_http_sample_is_called_with_the_vendors_client_streamed_and_not_and_refuses_an_unknown_key()
    {
        var output = await RunAsync("OverHttp");
        output.Should().Contain("acme: Hello from behind the gateway. (10 in, 5 out)")
            .And.Contain("acme, streamed: Hello from behind the gateway.")
            .And.Contain("unknown key: HTTP 401");
    }

    private static async Task<string> RunAsync(string sample)
    {
        var dll = Path.Combine(Samples.Root, "samples", sample, "bin", "Debug", "net10.0", $"{sample}.dll");
        File.Exists(dll).Should().BeTrue("the sample is built with the tests");
        var start = new ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await process.WaitForExitAsync(timeout.Token);
        process.ExitCode.Should().Be(0, await error);
        return (await output).ReplaceLineEndings("\n");
    }
}
