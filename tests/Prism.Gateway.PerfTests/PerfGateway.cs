using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prism.Gateway.Testing;

namespace Prism.Gateway.PerfTests;

/// <summary>A gateway on the system clock with the in-memory stores, over provider clients chosen by model name. Rate limiting is on, with
/// deployment limits that never wait; redaction is off. The fake clock of <c>GatewayTestHost</c> would make these measurements meaningless.</summary>
internal sealed class PerfGateway : IAsyncDisposable
{
    private readonly List<IHostedService> _hosted;

    private PerfGateway(ServiceProvider services, List<IHostedService> hosted)
    {
        Services = services;
        _hosted = hosted;
        Gateway = services.GetRequiredService<IModelGateway>();
    }

    public ServiceProvider Services { get; }

    public IModelGateway Gateway { get; }

    public static async Task<PerfGateway> StartAsync(IReadOnlyDictionary<string, IChatClient> models)
    {
        var values = new Dictionary<string, string?>
        {
            ["Prism:Gateway:RateLimits:Connections:scripted:RequestsPerMinute"] = "100000000",
            ["Prism:Gateway:RateLimits:Connections:scripted:TokensPerMinute"] = "100000000000",
            ["Prism:Gateway:Retry:MaxAttempts"] = "1",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var scripted = new ScriptedModelProvider();
        foreach (var (model, client) in models)
        {
            scripted.SetChatClient(model, client);
        }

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

        return new PerfGateway(built, hosted);
    }

    public static ModelRequest Request(string tenant, string model) => new()
    {
        Tenant = tenant,
        Target = new ModelRef("scripted", model),
        Use = new ModelUse("perf"),
    };

    /// <summary>One whole chat call: the client from the gateway, then the response.</summary>
    public async Task<ChatResponse> ChatAsync(string tenant, string model, CancellationToken ct)
    {
        var client = await Gateway.GetChatClientAsync(Request(tenant, model), ct);
        return await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], cancellationToken: ct);
    }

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

/// <summary>A provider client that answers after a delay on the system clock (none by default), and keeps the time it spent itself, so a
/// caller can subtract it from a call's duration to get the gateway's overhead. Thread safe; <see cref="LastElapsedTicks"/> is meaningful
/// only when calls on this client do not overlap.</summary>
internal sealed class DelayedChatClient(TimeSpan delay = default) : IChatClient
{
    private long _lastElapsedTicks;
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Stopwatch ticks the last call spent inside this client.</summary>
    public long LastElapsedTicks => Interlocked.Read(ref _lastElapsedTicks);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _calls);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken);
        }

        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 },
        };
        Interlocked.Exchange(ref _lastElapsedTicks, Stopwatch.GetTimestamp() - start);
        return response;
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
