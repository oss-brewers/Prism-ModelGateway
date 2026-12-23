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
