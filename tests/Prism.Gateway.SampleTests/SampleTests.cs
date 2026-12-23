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

/// <summary>The Echo API's wire protocol, for the conformance suite.</summary>
public sealed class EchoWire : ConformanceWire
{
    public override HttpResponseMessage Chat(ConformanceRequest request, ScriptedResponse response) =>
        JsonResponse(new { text = response.Text, input_tokens = response.Usage?.InputTokenCount ?? 0, output_tokens = response.Usage?.OutputTokenCount ?? 0 });

    public override HttpResponseMessage Failure(ConformanceFailure failure)
    {
        var response = JsonResponse(new { error = "scripted" }, (HttpStatusCode)failure.Status);
        if (failure.RetryAfterSeconds is { } s)
        {
            response.Headers.TryAddWithoutValidation("retry-after", s.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return response;
    }
}

/// <summary>TCK-MODEL-CHAT on the third party's provider: one derived class.</summary>
[Trait("Category", "Samples")]
public sealed class ThirdPartyProviderSampleTests : ChatModelConformance
{
    protected override string ModelName => "echo-1";
    protected override IReadOnlyList<string> ParametersOnTheWire => [];
    protected override IChatModelProvider CreateProvider() => new EchoModelProvider();
    protected override IConformanceBackend CreateBackend(IChatModelProvider provider) => new HttpConformanceBackend(new ConformanceEndpoint(new EchoWire()));

    [Fact]
    public async Task A_host_registers_it_and_a_call_goes_through_the_full_pipeline()
    {
        var endpoint = new ConformanceEndpoint(new EchoWire());
        endpoint.EnqueueChat(ScriptedResponse.WithText("echoed", 4, 2));
        await using var host = await GatewayTestHost.Create().WithGateway(g => g.AddModelProvider<EchoModelProvider>())
            .WithSetting("Connections:echo:Provider", "echo").WithSetting("Connections:echo:Credential", "echo-key").WithSetting("Secrets:echo-key", "echo-secret-123456")
            .WithServices(s => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Net.IGatewayTransportFactory>(s, new OneHandler(endpoint)))
            .BuildAsync();
        var response = await (await host.Gateway.GetChatClientAsync(host.Request("echo/echo-1"), default)).GetResponseAsync("hi");
        response.Text.Should().Be("echoed");
        response.GetGatewayUsage()!.InputTokens.Should().Be(4);
    }

    private sealed class OneHandler(HttpMessageHandler handler) : Net.IGatewayTransportFactory
    {
        public HttpMessageHandler Create(Uri endpoint, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback) => handler;
    }
}
