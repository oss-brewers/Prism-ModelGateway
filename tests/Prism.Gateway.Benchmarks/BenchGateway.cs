using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prism.Gateway;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Benchmarks;

/// <summary>A gateway on the system clock with the in-memory stores, over provider clients that cost nothing, so what is measured is the gateway.</summary>
public sealed class BenchGateway : IAsyncDisposable
{
    private readonly List<IHostedService> _hosted;

    private BenchGateway(ServiceProvider services, List<IHostedService> hosted)
    {
        Services = services;
        _hosted = hosted;
        Gateway = services.GetRequiredService<IModelGateway>();
    }

    public ServiceProvider Services { get; }

    public IModelGateway Gateway { get; }

    /// <summary>Builds and starts a gateway. Rate limiting is on with limits that never wait; redaction is off.</summary>
    public static async Task<BenchGateway> StartAsync(IChatClient provider, Dictionary<string, string?>? settings = null, string model = "bench-chat")
    {
        var values = new Dictionary<string, string?>
        {
            ["Prism:Gateway:RateLimits:Connections:scripted:RequestsPerMinute"] = "100000000",
            ["Prism:Gateway:RateLimits:Connections:scripted:TokensPerMinute"] = "100000000000",
            ["Prism:Gateway:Retry:MaxAttempts"] = "1",
        };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var scripted = new ScriptedModelProvider();
        scripted.SetChatClient(model, provider);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPrismGateway(configuration).AddModelProvider(scripted).AddDefaultConnection(new DefaultConnectionRegistration("scripted", scripted.Id));
        var built = services.BuildServiceProvider();
        var hosted = built.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
        {
            await service.StartAsync(CancellationToken.None);
        }

        return new BenchGateway(built, hosted);
    }

    public static ModelRequest Request(string tenant = "bench-tenant", string model = "bench-chat") => new()
    {
        Tenant = tenant,
        Target = new ModelRef("scripted", model),
        Use = new ModelUse("bench"),
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var service in _hosted.AsEnumerable().Reverse())
        {
            await service.StopAsync(CancellationToken.None);
            if (service is IHostedLifecycleService lifecycle)
            {
                await lifecycle.StoppedAsync(CancellationToken.None);
            }
        }

        await Services.DisposeAsync();
    }
}

/// <summary>A provider client that answers at once, optionally after a delay on the system clock, with usage and a finish reason.</summary>
public sealed class InstantChatClient(TimeSpan delay = default, int streamedUpdates = 0) : IChatClient
{
    private static readonly UsageDetails Usage = new() { InputTokenCount = 10, OutputTokenCount = 5 };

    /// <summary>The timestamp each streamed update was produced at, by update index, for the latency measurement.</summary>
    public long[] Produced { get; } = new long[Math.Max(1, streamedUpdates)];

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken);
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = Usage.InputTokenCount, OutputTokenCount = Usage.OutputTokenCount },
            ModelId = "bench-chat",
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        for (var i = 0; i < streamedUpdates; i++)
        {
            var update = new ChatResponseUpdate(ChatRole.Assistant, "tok ") { MessageId = "m", ResponseId = "r" };
            if (i == streamedUpdates - 1)
            {
                update.FinishReason = ChatFinishReason.Stop;
                update.Contents.Add(new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = streamedUpdates }));
            }

            Produced[i] = Stopwatch.GetTimestamp();
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
