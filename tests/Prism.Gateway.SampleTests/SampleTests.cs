using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Prism.Gateway.Conformance;
using Prism.Gateway.Providers;
using Prism.Gateway.Testing;
using ThirdPartyProvider;

namespace Prism.Gateway.SampleTests;

internal static class Samples
{
    public static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(directory!.FullName, "Prism.Gateway.slnx")))
            {
                directory = directory.Parent;
            }

            return directory.FullName;
        }
    }
}

[Trait("Category", "Samples")]
public sealed class QuickStartSampleTests
{
    [Fact]
    public async Task The_quick_start_builds_and_runs_with_the_scripted_model()
    {
        var dll = Path.Combine(Samples.Root, "samples", "QuickStart", "bin", "Debug", "net10.0", "QuickStart.dll");
        File.Exists(dll).Should().BeTrue("the sample is built with the tests");
        var start = new ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("Prism__Gateway__Secrets__anthropic");
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, await process.StandardError.ReadToEndAsync());
        output.Should().Contain("Hello there, friend!");
    }

    [Fact]
    public void Its_application_code_is_at_most_10_lines()
    {
        var lines = File.ReadAllLines(Path.Combine(Samples.Root, "samples", "QuickStart", "Program.cs"))
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("using ", StringComparison.Ordinal)).ToList();
        lines.Count.Should().BeLessThanOrEqualTo(10, string.Join("\n", lines));
    }
}
