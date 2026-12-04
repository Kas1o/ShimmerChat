namespace ShimmerChatBuiltin.Tests.API;

/// <summary>
/// 模型选择列表的过滤与键盘高亮规则：API 设置页的候选列表由组件自绘，
/// 这里覆盖「有匹配 / 无匹配 / 边界移动」三类行为，避免组件里再散落第二套规则。
/// </summary>
public class ModelOptionListTests
{
    private static readonly string[] Models =
    [
        "gpt-4o",
        "gpt-4o-mini",
        "deepseek-v4-flash",
        "Claude-Sonnet"
    ];

    [Fact]
    public void Filter_WithBlankQuery_ReturnsAllOptionsInOrder()
    {
        ModelOptionList.Filter(Models, "   ").Should().Equal(Models);
        ModelOptionList.Filter(Models, null).Should().Equal(Models);
    }

    [Fact]
    public void Filter_MatchesCaseInsensitiveSubstring_AndKeepsSourceOrder()
    {
        ModelOptionList.Filter(Models, "GPT-4o")
            .Should().Equal("gpt-4o", "gpt-4o-mini");
    }

    [Fact]
    public void Filter_WhenNothingMatches_ReturnsEmptyList()
    {
        ModelOptionList.Filter(Models, "not-a-model").Should().BeEmpty();
    }

    [Fact]
    public void MoveActive_EntersFromThePressedDirection()
    {
        ModelOptionList.MoveActive(-1, 1, Models.Length).Should().Be(0);
        ModelOptionList.MoveActive(-1, -1, Models.Length).Should().Be(Models.Length - 1);
    }

    [Fact]
    public void MoveActive_ClampsInsteadOfWrappingAtBothEnds()
    {
        ModelOptionList.MoveActive(0, -1, Models.Length).Should().Be(0);
        ModelOptionList.MoveActive(Models.Length - 1, 1, Models.Length)
            .Should().Be(Models.Length - 1);
    }

    [Fact]
    public void MoveActive_WithoutOptions_ClearsHighlight()
    {
        ModelOptionList.MoveActive(-1, 1, 0).Should().Be(-1);
    }
}
