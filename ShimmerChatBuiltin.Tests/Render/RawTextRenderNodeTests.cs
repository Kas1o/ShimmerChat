using System.Net;
using FluentAssertions;
using Moq;
using ShimmerChatBuiltin.Misc.Node.Render;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Render;

/// <summary>
/// RawTextRenderNode：把原始纯文本转义成可安全显示的 HTML 文本，不解析 Markdown 与 HTML。
/// </summary>
public class RawTextRenderNodeTests
{
    private static RenderEnv CreateEnv(string content) =>
        new(content, new Mock<ITreeNodeSerializer>().Object, new Mock<IKVDataService>().Object);

    private static string Run(string content, RenderEnv? env = null)
    {
        env ??= CreateEnv(content);
        new RawTextRenderNode().Execute(new RenderNodeExecutionContext(env));
        return env.GetContent();
    }

    [Fact]
    public void RustGenerics_AreEscapedAndFollowingTextStaysVisible()
    {
        const string raw =
            "```rust\nfn merge<T: Ord>(v: &mut [T], mid: usize) {\n" +
            "    // Sort the blocks on their anchor elements, while\n" +
            "    let tail = \"still here\";\n}\n```";

        var result = Run(raw);

        result.Should().Contain("fn merge&lt;T: Ord&gt;(v: &amp;mut [T], mid: usize) {");
        result.Should().Contain("// Sort the blocks on their anchor elements, while");
        result.Should().Contain("let tail = &quot;still here&quot;;");
        result.Should().NotContain("<T:");
        WebUtility.HtmlDecode(result).Should().Be(raw);
    }

    [Fact]
    public void RawHtml_IsDisplayedAsTextInsteadOfBeingInterpreted()
    {
        const string raw =
            "<img src=x onerror=alert(1)><script>alert(2)</script>" +
            "<style>body { display: none }</style><p>plain</p>";

        var result = Run(raw);

        result.Should().NotContain("<img");
        result.Should().NotContain("<script");
        result.Should().NotContain("<style");
        result.Should().NotContain("<p>");
        WebUtility.HtmlDecode(result).Should().Be(raw);
    }

    [Fact]
    public void ComparisonOperators_AreEscapedAsText()
    {
        const string raw = "if (a < b && c > d) { x = \"y\"; }";

        Run(raw).Should().Be("if (a &lt; b &amp;&amp; c &gt; d) { x = &quot;y&quot;; }");
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text without special characters")]
    [InlineData("多行\n文本\t保持原样")]
    public void TextWithoutHtmlSignificantCharacters_IsUnchangedAndDoesNotRecordChange(string raw)
    {
        var env = CreateEnv(raw);

        var result = Run(raw, env);

        result.Should().Be(raw);
        env.ChangeLog.Should().BeEmpty();
    }

    [Fact]
    public void EscapedOutput_RecordsChangeLog()
    {
        var env = CreateEnv("fn merge<T: Ord>(v: &mut [T])");

        var result = Run(env.GetContent(), env);

        result.Should().Be("fn merge&lt;T: Ord&gt;(v: &amp;mut [T])");
        env.ChangeLog.Should().ContainSingle();
        env.ChangeLog[0].NodeType.Should().Be(nameof(RawTextRenderNode));
        env.ChangeLog[0].After.Should().Be(result);
    }

    [Fact]
    public void EscapedThinking_SurvivesFollowingHtmlSanitizerWithoutLosingText()
    {
        const string raw =
            "Now let me look at this code's `merge`:\n```rust\n" +
            "fn merge<T: Ord>(v: &mut [T], mid: usize) {\n" +
            "    if v[i * B] < v[i * B + B - 1] { v.swap(i * B, i * B + B - 1); }\n" +
            "    // Sort the blocks on their anchor elements, while\n" +
            "    let untouched_tail = true;\n}\n```\nThe end.";
        var env = CreateEnv(raw);
        var context = new RenderNodeExecutionContext(env);

        new RawTextRenderNode().Execute(context);
        new HtmlSanitizeNode().Execute(context);

        var result = env.GetContent();
        result.Should().Contain("&lt;T: Ord&gt;");
        result.Should().Contain("// Sort the blocks on their anchor elements, while");
        result.Should().Contain("let untouched_tail = true;");
        result.Should().Contain("The end.");
        result.Should().NotContain("<T:");
        WebUtility.HtmlDecode(result).Should().Be(raw);
    }
}
