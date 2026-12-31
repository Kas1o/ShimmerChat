using FluentAssertions;

namespace ShimmerChatLib.Tests;

public class UnicodeTextTests
{
    [Fact]
    public void ValidText_ReturnsSameInstance()
    {
        const string text = "普通文本 with emoji 😀 and flag 🇨🇳";

        var normalized = UnicodeText.ReplaceUnpairedSurrogates(text, out var replaced);

        replaced.Should().Be(0);
        ReferenceEquals(normalized, text).Should().BeTrue();
    }

    [Fact]
    public void UnpairedHighSurrogate_IsReplacedWithoutTouchingNeighbours()
    {
        var text = "前缀" + '\uD83D' + "后缀";

        var normalized = UnicodeText.ReplaceUnpairedSurrogates(text, out var replaced);

        replaced.Should().Be(1);
        normalized.Should().Be("前缀\uFFFD后缀");
    }

    [Fact]
    public void UnpairedLowSurrogate_AndReversedPair_AreReplaced()
    {
        var text = '\uDE00' + "a" + '\uDE00' + '\uD83D' + "b";

        var normalized = UnicodeText.ReplaceUnpairedSurrogates(text, out var replaced);

        replaced.Should().Be(3);
        normalized.Should().Be("\uFFFDa\uFFFD\uFFFDb");
    }

    [Fact]
    public void TrailingHighSurrogate_IsReplaced()
    {
        var normalized = UnicodeText.ReplaceUnpairedSurrogates("ok" + '\uD83D', out var replaced);

        replaced.Should().Be(1);
        normalized.Should().Be("ok\uFFFD");
    }
}
