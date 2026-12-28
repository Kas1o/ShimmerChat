using FluentAssertions;
using ShimmerChatLib.ChatView;

namespace ShimmerChatLib.Tests;

/// <summary>
/// 中央内容区宽度偏好的边界：显示宽度限制在可读范围内，持久化文本严格解析，
/// 越界或损坏的值必须显式失败，由界面记录告警并回退默认值。
/// </summary>
public class ChatContentWidthTests
{
    [Theory]
    [InlineData("480", 480)]
    [InlineData("960", 960)]
    [InlineData("1600", 1600)]
    public void TryParse_AcceptsInRangePersistedWidths(string raw, int expected)
    {
        ChatContentWidth.TryParse(raw, out var width).Should().BeTrue();
        width.Should().Be(expected);
        ChatContentWidth.IsValid(expected).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("abc")]
    [InlineData("479")]
    [InlineData("1601")]
    [InlineData("-960")]
    [InlineData("960.5")]
    [InlineData("960px")]
    [InlineData("999999999999999999999")]
    public void TryParse_RejectsMissingOrInvalidPersistedWidths(string? raw)
    {
        ChatContentWidth.TryParse(raw, out var width).Should().BeFalse();
        width.Should().Be(ChatContentWidth.Default);
        ChatContentWidth.IsValid(width).Should().BeTrue();
    }

    [Fact]
    public void Default_IsWithinValidRangeAndFormattedInvariantly()
    {
        ChatContentWidth.IsValid(ChatContentWidth.Default).Should().BeTrue();
        ChatContentWidth.Format(1180).Should().Be("1180");
    }
}
