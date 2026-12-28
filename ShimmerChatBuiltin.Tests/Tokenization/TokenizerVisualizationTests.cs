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

    [Fact]
    public void ByteOffsetMap_ConvertsUtf8ByteOffsetsToUtf16CharacterOffsets()
    {
        const string text = "加载当前";
        var map = new TokenizerByteOffsetMap(text);

        map.ToCharRange(0, 6).Should().Be((0, 2));
        map.ToCharRange(6, 12).Should().Be((2, 4));
        map.ToCharRange(0, 3).Should().Be((0, 1));
        map.ToCharRange(3, 6).Should().Be((1, 2));
        // 区间跨越“加”的最后一个字节和“载”的第一个字节时扩展到完整字符范围。
        map.ToCharRange(2, 4).Should().Be((0, 2));
        map.ToCharRange(12, 12).Should().Be((4, 4));
        map.ToCharRange(24, 30).Should().Be((4, 4));
    }

    [Fact]
    public void ByteOffsetMap_HandlesSurrogatePairsMixedWithAscii()
    {
        const string text = "a😁b";
        var map = new TokenizerByteOffsetMap(text);

        map.ToCharRange(0, 1).Should().Be((0, 1));
        map.ToCharRange(1, 5).Should().Be((1, 3));
        map.ToCharRange(1, 3).Should().Be((1, 3));
        map.ToCharRange(5, 6).Should().Be((3, 4));
        map.ToCharRange(6, 6).Should().Be((4, 4));
        map.ToCharRange(99, 100).Should().Be((4, 4));
    }

    [Fact]
    public void ByteOffsetMap_EmptyText_ReturnsZeroRange()
    {
        var map = new TokenizerByteOffsetMap(string.Empty);

        map.ToCharRange(0, 0).Should().Be((0, 0));
        map.ToCharRange(1, 2).Should().Be((0, 0));
    }

    [Fact]
    public void ByteOffsetMap_ChineseTokensProduceFullReadableHighlight()
    {
        const string text = "加载当前";
        var map = new TokenizerByteOffsetMap(text);
        var ranges = new[] { map.ToCharRange(0, 6), map.ToCharRange(6, 12) };
        var tokens = new[]
        {
            new TokenViewItem(0, 1, "加载", ranges[0].Start, ranges[0].End, false, null),
            new TokenViewItem(1, 2, "当前", ranges[1].Start, ranges[1].End, false, null)
        };

        var result = TokenizerVisualization.Build(text, tokens);

        result.Segments.Should().Equal(
            new TokenTextSegment("加载", 0, false),
            new TokenTextSegment("当前", 1, false));
    }

    [Fact]
    public void ToVisibleTokenText_MakesWhitespaceVisible()
    {
        TokenizerVisualization.ToVisibleTokenText(" \n\r\t字").Should().Be("␠↵␍⇥字");
        TokenizerVisualization.ToVisibleTokenText("").Should().BeEmpty();
        TokenizerVisualization.ToVisibleTokenText(null).Should().BeEmpty();
    }

    [Fact]
    public void NativeTokenizer_ChineseOffsetsAndSingleTokenDecode_AreReadable()
    {
        var directory = Path.Combine(Path.GetTempPath(), "shimmer-viz-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "tokenizer.json");
            File.WriteAllText(path, """
            {
              "version": "1.0",
              "truncation": null,
              "padding": null,
              "added_tokens": [],
              "normalizer": null,
              "pre_tokenizer": { "type": "Whitespace" },
              "post_processor": null,
              "decoder": null,
              "model": {
                "type": "WordLevel",
                "vocab": { "[UNK]": 0, "加载": 1, "当前": 2 },
                "unk_token": "[UNK]"
              }
            }
            """);

            using var tokenizer = Tokenizers.HuggingFace.Tokenizer.Tokenizer.FromFile(path);
            var encoded = tokenizer.Encode("加载 当前", true,
                includeTokens: true, includeOffsets: true).First();
            var map = new TokenizerByteOffsetMap("加载 当前");

            encoded.Ids.Should().Equal(1u, 2u);
            map.ToCharRange(encoded.Offsets[0].Start, encoded.Offsets[0].End).Should().Be((0, 2));
            map.ToCharRange(encoded.Offsets[1].Start, encoded.Offsets[1].End).Should().Be((3, 5));
            tokenizer.Decode([encoded.Ids[0]], false).Should().Be("加载");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
