using ShimmerChatBuiltin.Tokenization;

namespace ShimmerChatBuiltin.Tests.Tokenization;

public class TokenizerVisualizationTests
{
    private static TokenViewItem Token(
        int index, string text, int start, int end, bool special = false) =>
        new(index, (uint)(index + 1), text, start, end, special, null);

    [Fact]
    public void Build_MapsOffsetsToSourceSegmentsAndKeepsGaps()
    {
        const string text = "hello world";
        var tokens = new[]
        {
            Token(0, "hello", 0, 5),
            Token(1, "world", 6, 11)
        };

        var result = TokenizerVisualization.Build(text, tokens);

        result.HasZeroWidthTokens.Should().BeFalse();
        result.Segments.Should().Equal(
            new TokenTextSegment("hello", 0, false),
            new TokenTextSegment(" ", null, false),
            new TokenTextSegment("world", 1, false));
        string.Concat(result.Segments.Select(s => s.Text)).Should().Be(text);
    }

    [Fact]
    public void Build_ZeroWidthSpecialTokens_AreNotRenderedAsSourceSegments()
    {
        const string text = "hi";
        var tokens = new[]
        {
            Token(0, "[CLS]", 0, 0, special: true),
            Token(1, "hi", 0, 2),
            Token(2, "[SEP]", 2, 2, special: true)
        };

        var result = TokenizerVisualization.Build(text, tokens);

        result.HasZeroWidthTokens.Should().BeTrue();
        result.Segments.Should().Equal(new TokenTextSegment("hi", 1, false));
    }

    [Fact]
    public void Build_OutOfRangeAndOverlappingOffsets_AreClampedWithoutLosingText()
    {
        const string text = "abc";
        var tokens = new[]
        {
            Token(0, "abc", 0, 10),
            Token(1, "b", 1, 2),
            Token(2, "tail", 9, 12)
        };

        var result = TokenizerVisualization.Build(text, tokens);

        result.Segments.Should().Equal(new TokenTextSegment("abc", 0, false));
        result.HasZeroWidthTokens.Should().BeTrue("the out-of-range tail clamps to a zero-width interval");
        string.Concat(result.Segments.Select(s => s.Text)).Should().Be(text);
    }

    [Fact]
    public void Build_SpecialCoveredText_IsFlaggedOnSegment()
    {
        var tokens = new[] { Token(0, "<s>", 0, 3, special: true) };

        var result = TokenizerVisualization.Build("<s>", tokens);

        result.Segments.Should().Equal(new TokenTextSegment("<s>", 0, true));
    }

    [Fact]
    public void Build_EmptyTextOrEmptyTokens_ReturnsSafeEmptyResult()
    {
        TokenizerVisualization.Build("", [Token(0, "[CLS]", 0, 0, special: true)])
            .HasZeroWidthTokens.Should().BeTrue();
        TokenizerVisualization.Build("", [Token(0, "x", 0, 1)])
            .HasZeroWidthTokens.Should().BeTrue();
        TokenizerVisualization.Build("abc", [])
            .Should().BeEquivalentTo(new TokenVisualization([], false));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 2)]
    public void Build_AllZeroWidthTokens_KeepsEntireTextPlain(int start, int end)
    {
        var result = TokenizerVisualization.Build("ab", [Token(0, "<pad>", start, end, special: true)]);

        result.HasZeroWidthTokens.Should().BeTrue();
        result.Segments.Should().Equal(new TokenTextSegment("ab", null, false));
    }
}
