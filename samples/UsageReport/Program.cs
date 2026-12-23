// Usage and cost (design 04): every call is metered; a report sums the ledger by model and feature, and a usage sink sees each record as it is written,
// as a billing system or a data lake would. A scripted model stands in for the vendor's, so the sample runs anywhere.
using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prism.Gateway;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;
using Prism.Gateway.Providers;
using Prism.Gateway.Testing;
using Prism.Gateway.Usage;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    // Prices per million tokens, in Prism:Gateway:Currency (USD by default). A model with no price is metered and its cost is left unknown.
    ["Prism:Gateway:Prices:vendor/fast:InputPerMillion"] = "0.50",
    ["Prism:Gateway:Prices:vendor/fast:OutputPerMillion"] = "1.50",
    ["Prism:Gateway:Prices:vendor/smart:InputPerMillion"] = "3.00",
    ["Prism:Gateway:Prices:vendor/smart:OutputPerMillion"] = "15.00",
});
var vendor = new ScriptedModelProvider("vendor");
vendor.AddChatModel("fast", new ScriptedChatClient(new ScriptedResponse { Text = "Short.", Repeat = true, Usage = new UsageDetails { InputTokenCount = 1_200, OutputTokenCount = 300 } }));
vendor.AddChatModel("smart", new ScriptedChatClient(new ScriptedResponse { Text = "Long.", Repeat = true, Usage = new UsageDetails { InputTokenCount = 4_000, OutputTokenCount = 1_000 } }));
var sink = new ConsoleUsageSink();
builder.Services.AddPrismGateway(builder.Configuration, o => o.Tenancy.SingleTenant())
    .AddModelProvider(vendor)
    .AddDefaultConnection(new DefaultConnectionRegistration("vendor", vendor.Id))
    .AddUsageSink(sink)
    .UseAuthorizer<ReaderAuthorizer>();
using var host = builder.Build();
await host.StartAsync();

var gateway = host.Services.GetRequiredService<IModelGateway>();
foreach (var (model, feature, times) in new[] { ("vendor/fast", "support.reply", 3), ("vendor/smart", "support.summary", 2), ("vendor/fast", "search.rewrite", 1) })
{
    var chat = await gateway.GetChatClientAsync(ModelRequest.For(model, feature), default);
    for (var i = 0; i < times; i++)
    {
        var response = await chat.GetResponseAsync("Hello");
        var usage = response.GetGatewayUsage()!; // the call's own usage and cost, at once
        Console.WriteLine($"call   {feature,-16} {model,-13} {usage.InputTokens,6} in {usage.OutputTokens,6} out  {Money(usage.Cost)}");
    }
}

// Records reach the ledger in the background; a report reads what has been flushed.
await host.Services.GetRequiredService<IUsageRecorder>().FlushAsync(default);
var reader = host.Services.GetRequiredService<IUsageReader>();
var today = DateTimeOffset.UtcNow.Date;
var sums = await reader.SumAsync(ReaderAuthorizer.Reader, GatewayTenants.Default,
    new UsageSumQuery(new UsageFilter { From = today, To = today.AddDays(1) }, [UsageDimension.Model, UsageDimension.Feature]), default);
Console.WriteLine();
Console.WriteLine($"{"model",-13} {"feature",-16} {"calls",5} {"input",8} {"output",8} {"cost",10}");
foreach (var sum in sums.OrderBy(s => s.Group[UsageDimension.Model], StringComparer.Ordinal).ThenBy(s => s.Group[UsageDimension.Feature], StringComparer.Ordinal))
{
    Console.WriteLine($"{sum.Group[UsageDimension.Model],-13} {sum.Group[UsageDimension.Feature],-16} {sum.Calls,5} {sum.InputTokens,8} {sum.OutputTokens,8} {Money(sum.Cost),10}");
}

Console.WriteLine($"{"total",-30} {sums.Sum(s => s.Calls),5} {sums.Sum(s => s.InputTokens),8} {sums.Sum(s => s.OutputTokens),8} {Money(sums.Sum(s => s.Cost ?? 0m)),10}");
await host.StopAsync(); // an ordered shutdown drains the recorder and the sinks
Console.WriteLine($"The sink saw {sink.Count} records.");

static string Money(decimal? cost) => cost is { } c ? c.ToString("0.000000", CultureInfo.InvariantCulture) + " USD" : "unknown";

/// <summary>A usage sink: it gets every batch the recorder writes. A slow or failing sink holds up neither the ledger nor any call.</summary>
internal sealed class ConsoleUsageSink : IUsageSink
{
    private int _count;

    public string Name => "console";

    public int Count => Volatile.Read(ref _count);

    public ValueTask WriteAsync(IReadOnlyList<UsageRecord> records, CancellationToken ct)
    {
        Interlocked.Add(ref _count, records.Count);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Grants the reading of usage to the sample's reader only. A real host checks its identity provider's claims.</summary>
internal sealed class ReaderAuthorizer : IGatewayAuthorizer
{
    public static ClaimsPrincipal Reader { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "finance")], "sample"));

    public ValueTask<bool> IsGrantedAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct) =>
        ValueTask.FromResult(permission == GatewayPermissions.UsageRead && caller.FindFirst(ClaimTypes.NameIdentifier)?.Value == "finance");
}
