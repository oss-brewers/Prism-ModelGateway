using Microsoft.Extensions.AI;
using Prism.Gateway.Tokenizers;

namespace Prism.Gateway.Tokenizers.Tests;

[Trait("Category", "Unit")]
public sealed class TokenCounterTests
{
    [Theory]
    [InlineData("o200k_base", "Hello, world!", 4)]
    [InlineData("cl100k_base", "Hello, world!", 4)]
    [InlineData("o200k_base", "", 0)]
    public void An_exact_counter_matches_reference_counts_for_sample_texts(string tokenizer, string text, int expected)
    {
        var counter = new TiktokenCounterProvider().GetCounter(tokenizer)!;
        counter.IsApproximate.Should().BeFalse();
        counter.Count(text).Should().Be(expected);
    }

    [Fact]
    public void An_unknown_tokenizer_identifier_has_no_exact_counter() => new TiktokenCounterProvider().GetCounter("sentencepiece-x").Should().BeNull();

    [Fact]
    public void Messages_add_their_framing()
    {
        var counter = new TiktokenCounterProvider().GetCounter("o200k_base")!;
        counter.Count([new ChatMessage(ChatRole.User, "Hello, world!")]).Should().Be(4 + 4);
    }
}

[Trait("Category", "Unit")]
public sealed class TokenCounterFramingTests
{
    private static ITokenCounter Counter() => new TiktokenCounterProvider().GetCounter("o200k_base")!;

    [Fact]
    public void A_function_call_counts_its_name_and_its_arguments()
    {
        var counter = Counter();
        var arguments = new Dictionary<string, object?> { ["city"] = "Lisbon", ["days"] = 3 };
        var call = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "get_weather", arguments)]);
        var expected = 4 + counter.Count("get_weather") + counter.Count(System.Text.Json.JsonSerializer.Serialize(arguments, AIJsonUtilities.DefaultOptions));

        counter.Count([call]).Should().Be(expected);
    }

    [Fact]
    public void The_instructions_and_each_tool_of_the_options_are_counted()
    {
        var counter = Counter();
        var function = AIFunctionFactory.Create((string city) => "sunny", "get_weather", "The weather in a city.");
        var options = new ChatOptions { Instructions = "Answer briefly.", Tools = [function, new HostedWebSearchTool()] };
        var message = new ChatMessage(ChatRole.User, "Hello");

        var withoutOptions = counter.Count([message]);
        var withOptions = counter.Count([message], options);

        var expectedExtra = counter.Count("Answer briefly.") + counter.Count(function.Name) + counter.Count(function.Description) + counter.Count(function.JsonSchema.GetRawText())
            + counter.Count(new HostedWebSearchTool().Name);
        (withOptions - withoutOptions).Should().Be(expectedExtra);
        counter.Count([message], new ChatOptions()).Should().Be(withoutOptions, "options with nothing in them add nothing");
    }

    [Fact]
    public void Each_identifier_has_one_counter_and_messages_must_not_be_null()
    {
        var provider = new TiktokenCounterProvider();
        foreach (var id in TiktokenCounterProvider.Identifiers)
        {
            provider.GetCounter(id).Should().BeSameAs(provider.GetCounter(id), "a counter is built once per identifier");
        }

        Counter().Invoking(c => c.Count((IEnumerable<ChatMessage>)null!)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void AddTokenizers_registers_the_provider_once()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var builder = new PrismGatewayBuilder(services);

        builder.AddTokenizers().AddTokenizers().Should().BeSameAs(builder);

        services.Where(d => d.ServiceType == typeof(ITokenCounterProvider)).Should().ContainSingle().Which.ImplementationType.Should().Be<TiktokenCounterProvider>();
        Action withoutBuilder = () => ((PrismGatewayBuilder)null!).AddTokenizers();
        withoutBuilder.Should().Throw<ArgumentNullException>();
    }
}
