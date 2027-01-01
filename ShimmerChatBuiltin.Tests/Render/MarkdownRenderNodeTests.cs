using FluentAssertions;
using Moq;
using ShimmerChatBuiltin.Misc.Node.Render;
using ShimmerChatBuiltin.Misc.Node.Render.Katex;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Render;

/// <summary>
/// MarkdownRenderNode 的公式渲染行为（KStyleMath / Markdig 管线缓存）。
/// </summary>
public class MarkdownRenderNodeTests
{
    private static string Render(string markdown,
        bool enableMath = true,
        MathOutputMode mathOutput = MathOutputMode.MathML,
        bool enablePipeTables = true,
        int maximumNestingDepth = 128)
    {
        var env = new RenderEnv(markdown,
            new Mock<ITreeNodeSerializer>().Object,
            new Mock<IKVDataService>().Object);
        var node = new MarkdownRenderNode
        {
            EnableMath = enableMath,
            MathOutput = mathOutput,
            EnablePipeTables = enablePipeTables,
            MaximumNestingDepth = maximumNestingDepth
        };

        node.Execute(new RenderNodeExecutionContext(env));
        return env.GetContent();
    }

    [Fact]
    public void InlineMath_ProducesMathMlByDefault()
    {
        var html = Render("欧拉恒等式 $e^{i\\pi}+1=0$ 成立");

        html.Should().Contain("<math");
        html.Should().NotContain("display=\"block\"");
        html.Should().NotContain("$e^{i\\pi}+1=0$");
    }

    [Fact]
    public void InlineMath_KatexHtmlMode_UsesKatexMarkup()
    {
        var html = Render("$x^2$", mathOutput: MathOutputMode.KatexHtml);

        html.Should().Contain("class=\"katex\"");
        html.Should().Contain("katex-html");
    }

    [Fact]
    public void DisplayMath_IsRenderedAsDisplayMath()
    {
        var mathml = Render("$$\\sum_{i=1}^n i$$");
        mathml.Should().Contain("display=\"block\"");

        var katex = Render("$$\n\\frac{1}{2}\n$$", mathOutput: MathOutputMode.KatexHtml);
        katex.Should().Contain("katex-display");
    }

    [Fact]
    public void BackslashDelimiters_AreRendered()
    {
        var html = Render("\\(a+b\\) 与 \\[c+d\\]");

        html.Should().Contain("<math");
        html.Should().Contain("display=\"block\"");
        html.Should().NotContain("\\(a+b\\)");
        html.Should().NotContain("\\[c+d\\]");
    }

    [Fact]
    public void EscapedDollar_IsNotTreatedAsDelimiter()
    {
        var html = Render("价格 \\$5 不变");

        html.Should().Contain("$5");
        html.Should().NotContain("<math");
    }

    [Fact]
    public void CurrencyAmounts_AreNotTreatedAsMath()
    {
        var html = Render("It costs $5 and $10 today");

        html.Should().Contain("$5 and $10");
        html.Should().NotContain("<math");
    }

    [Fact]
    public void UnclosedDelimiter_StaysLiteral()
    {
        var html = Render("未闭合 $x^2");

        html.Should().Contain("$x^2");
        html.Should().NotContain("<math");
    }

    [Fact]
    public void CodeSpan_IsNotParsedAsMath()
    {
        var html = Render("行内代码 `$x^2$` 原样保留");

        html.Should().Contain("<code>$x^2$</code>");
        html.Should().NotContain("<math");
    }

    [Fact]
    public void FencedCodeBlock_IsNotParsedAsMath()
    {
        var html = Render("```\n$a+b$\n```");

        html.Should().Contain("$a+b$");
        html.Should().NotContain("<math");
    }

    [Fact]
    public void MathDisabled_LeavesDelimitersUntouched()
    {
        var html = Render("$x^2$", enableMath: false);

        html.Should().Contain("$x^2$");
        html.Should().NotContain("<math");
    }

    [Fact]
    public void ParseError_ProducesKaTeXErrorMarkup()
    {
        var html = Render("$\\frac{1}$");

        html.Should().Contain("katex-error");
        html.Should().Contain("ParseError");
    }

    [Fact]
    public void PipeTables_StillRender()
    {
        var html = Render("| a | b |\n| - | - |\n| 1 | 2 |");

        html.Should().Contain("<table");
        html.Should().Contain("<div class=\"chat-table-scroll\">");
        html.IndexOf("<div class=\"chat-table-scroll\">", StringComparison.Ordinal)
            .Should().BeLessThan(html.IndexOf("<table", StringComparison.Ordinal));
        html.IndexOf("</table>", StringComparison.Ordinal)
            .Should().BeLessThan(html.IndexOf("</div>", StringComparison.Ordinal));
    }

    [Fact]
    public void PipeTables_PreserveColumnAlignmentInsideScrollContainer()
    {
        var html = Render("| a | b | c |\n| :--- | :---: | ---: |\n| 1 | 2 | 3 |");

        html.Should().Contain("text-align: left");
        html.Should().Contain("text-align: center");
        html.Should().Contain("text-align: right");
        html.Should().Contain("chat-table-scroll");
    }

    [Fact]
    public void RawHtmlTable_IsNotWrappedByMarkdownExtension()
    {
        var html = Render("<table><tr><td>raw</td></tr></table>");

        html.Should().Contain("<table>");
        html.Should().NotContain("chat-table-scroll");
    }

    [Fact]
    public void VeryLargePipeTable_IsRenderedInsteadOfHittingDepthLimit()
    {
        // 回归：Markdig 0.41 的管道表格解析器会为每个单元格产生嵌套结构，
        // 几千行的表格就会触发深度限制并抛「too deeply nested」。
        // 升级到 Markdig 1.x 后，这类表格必须正常渲染。
        var rows = Enumerable.Range(0, 5000).Select(i => $"| {i} | value-{i} |");
        var markdown = "| id | value |\n| --- | --- |\n" + string.Join('\n', rows);

        var html = Render(markdown);

        html.Should().Contain("<table");
        html.Should().Contain("value-4999");
        html.Should().NotContain("too deeply nested");
    }

    [Fact]
    public void VeryLargeFormattedPipeTable_IsRenderedWithDefaultNestingDepth()
    {
        // 回归：Markdig 1.6–1.8 把整张管道表格当作一个行内流解析，带格式的单元格会累积
        // 未闭合的强调分隔符容器，最终撞上写死的 LargeDepthLimit(10240)——它与 MaximumNestingDepth
        // 无关，默认配置下 1000×10 个加粗单元格就会抛「too deeply nested」。
        const int rowCount = 1000;
        const int columnCount = 10;
        var header = "| " + string.Join(" | ", Enumerable.Range(0, columnCount).Select(c => $"H{c}")) + " |";
        var separator = "| " + string.Join(" | ", Enumerable.Repeat("---", columnCount)) + " |";
        var rows = Enumerable.Range(0, rowCount)
            .Select(r => "| " + string.Join(" | ",
                Enumerable.Range(0, columnCount).Select(c => $"**v{r}-{c}**")) + " |");
        var markdown = header + "\n" + separator + "\n" + string.Join('\n', rows);

        var html = Render(markdown);

        html.Should().Contain("<table");
        html.Should().Contain("<strong>v999-9</strong>");
        html.Split("<strong>").Length.Should().Be(rowCount * columnCount + 1);
        html.Should().NotContain("**");
    }

    [Fact]
    public void LargeFormattedPipeTable_PreservesUnescapedPipeInsideInlineCode()
    {
        // 修复大表格深度问题时不能改用更严格的 GFM 块级表格解析：它会把代码段里的 `|`
        // 当成列分隔符，破坏模型常见的 ``| `a | b` | c |`` 输出。
        var rows = Enumerable.Range(0, 1500)
            .Select(r => $"| **{r}** | `a | b` | plain |");
        var markdown = "| id | code | note |\n| --- | --- | --- |\n" + string.Join('\n', rows);

        var html = Render(markdown);

        html.Should().Contain("<strong>1499</strong>");
        html.Should().Contain("<code>a | b</code>");
    }

    [Fact]
    public void MaximumNestingDepth_AllowsValidDeeplyNestedDocument()
    {
        var markdown = string.Concat(Enumerable.Repeat("> ", 200)) + "deep";

        var defaultRender = () => Render(markdown);
        defaultRender.Should().Throw<ArgumentException>().WithMessage("*too deeply nested*");

        var html = Render(markdown, maximumNestingDepth: 512);

        html.Should().Contain("deep");
        html.Split("<blockquote>").Length.Should().Be(200 + 1);
    }

    [Fact]
    public void MaximumNestingDepth_IsPartOfPipelineCacheKey()
    {
        var markdown = string.Concat(Enumerable.Repeat("> ", 200)) + "deep";

        // 先用高深度渲染以写入缓存，再用相同内容与默认深度渲染；若 key 漏掉深度，会复用旧管线而不报错。
        Render(markdown, maximumNestingDepth: 512).Should().Contain("deep");

        var defaultRender = () => Render(markdown);
        defaultRender.Should().Throw<ArgumentException>().WithMessage("*too deeply nested*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void InvalidMaximumNestingDepth_ThrowsParameterError(int maximumNestingDepth)
    {
        var act = () => Render("hello", maximumNestingDepth: maximumNestingDepth);

        var exception = act.Should().Throw<RenderNodeException>().Which;
        exception.Code.Should().Be(NodeErrorCodes.ParameterError);
        exception.Message.Should().Contain(maximumNestingDepth.ToString());
    }
}
