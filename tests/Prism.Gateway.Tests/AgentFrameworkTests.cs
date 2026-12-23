using System.ComponentModel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

/// <summary>WP-1.5: a gateway client is an <see cref="IChatClient"/> that Agent Framework drives as it is, with its own function invocation above it,
/// and each turn of the agent's loop is one metered call with the step's tags.</summary>
[Trait("Category", "Component")]
public sealed class AgentFrameworkTests
{
    [Fact]
    public async Task A_chat_client_agent_over_a_gateway_client_runs_its_tool_loop_and_each_turn_is_one_usage_record()
    {
        await using var host = await GatewayTestHost.Create().WithTenant("maf-tenant")
            .WithModel("chat-1", ScriptedResponse.WithToolCall("lookup", new Dictionary<string, object?> { ["city"] = "Lisbon" }), ScriptedResponse.WithText("It is sunny in Lisbon.", 20, 7))
            .BuildAsync();
        var request = host.Request("chat-1", "agents.weather") with
        {
            Use = new ModelUse("agents.weather") { Tags = new ModelCallTags { RunId = "run-maf", Agent = "weather-agent" } },
        };
        var client = await host.Gateway.GetChatClientAsync(request, default);
        var looked = new List<string>();
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions
        {
            Name = "weather-agent",
            ChatOptions = new ChatOptions { Tools = [AIFunctionFactory.Create(([Description("The city")] string city) => { looked.Add(city); return "sunny"; }, "lookup")] },
        });

        var session = await agent.CreateSessionAsync();
        var response = await agent.RunAsync("What is the weather in Lisbon?", session);

        response.Text.Should().Be("It is sunny in Lisbon.");
        looked.Should().Equal("Lisbon");
        await host.FlushAsync();
        var records = (await host.Ledger.QueryAsync("maf-tenant", new UsageQuery(new UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue }), default)).Records;
        records.Should().HaveCount(2, "the tool loop runs above the gateway client: two turns, two calls");
        records.Should().OnlyContain(r => r.Feature == "agents.weather" && r.Tags.RunId == "run-maf" && r.Tags.Agent == "weather-agent");
        records.Sum(r => r.OutputTokens).Should().Be(12);
    }
}
