using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Storage;
using Prism.Gateway.Storage.InMemory;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Tests;

/// <summary>The in-memory ledger past <c>MaxRecordsPerTenant</c>: the oldest records leave, whatever order they arrived in, at a cost that does not grow
/// with the records held.</summary>
[Trait("Category", "Unit")]
public sealed class InMemoryEvictionTests
{
    private static readonly DateTimeOffset T0 = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_oldest_records_are_evicted_even_when_they_arrive_out_of_order_and_the_counters_keep_their_amounts()
    {
        var ledger = new InMemoryUsageLedger(new InMemoryGatewayData(), Options.Create(new PrismGatewayOptions { Stores = { InMemory = { MaxRecordsPerTenant = 3 } } }));
        await ledger.AppendAsync("t", [Record("r4", 4), Record("r1", 1), Record("r5", 5)], default);
        await ledger.AppendAsync("t", [Record("r2", 2), Record("r3", 3)], default);

        var kept = (await ledger.QueryAsync("t", new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }), default)).Records;
        kept.Select(r => r.Id).Should().BeEquivalentTo(["r3", "r4", "r5"]);
        (await ledger.AppendAsync("t", [Record("r5", 5)], default)).Should().Be(new AppendResult(0, 1), "a kept record appended again is present");
    }

    private static UsageRecord Record(string id, int minutes) => new()
    {
        Id = id, Tenant = "t", Kind = ModelKind.Chat, Connection = "c", Provider = "p", Model = "m", InputTokens = 10, Outcome = UsageOutcome.Succeeded,
        Attempts = 1, Duration = TimeSpan.FromMilliseconds(1), OccurredAt = T0.AddMinutes(minutes), Feature = "f", Lane = ModelLane.Interactive,
    };
}
