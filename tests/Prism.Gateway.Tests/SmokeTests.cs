using Microsoft.Extensions.AI;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

[Trait("Category", "Component")]
public sealed class SmokeTests
{
    [Fact]
    public async Task A_chat_call_passes_the_pipeline_and_carries_usage()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("hello", 12, 3)).WithPrices("scripted/chat-1", 1m, 2m).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        var response = await chat.GetResponseAsync("hi");
        response.Text.Should().Be("hello");
        var usage = response.GetGatewayUsage();
        usage.Should().NotBeNull();
        usage!.InputTokens.Should().Be(12);
        usage.Cost.Should().Be(0.000018m);
        (await host.RecordsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_streamed_call_ends_with_the_usage_update()
    {
        await using var host = await GatewayTestHost.Create().WithModel("chat-1", ScriptedResponse.WithText("hello world", 4, 2)).BuildAsync();
        var chat = await host.ChatAsync("chat-1");
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in chat.GetStreamingResponseAsync("hi"))
        {
            updates.Add(u);
        }

        updates.ToChatResponse().Text.Should().Be("hello world");
        updates[^1].GetGatewayUsage()!.OutputTokens.Should().Be(2);
        updates.ToChatResponse().GetGatewayUsage().Should().NotBeNull();
    }
}
