using System.Text.RegularExpressions;
using FluentAssertions;
using Moq;
using ShimmerChatBuiltin.Misc.Node.Render;
using ShimmerChatBuiltin.Misc.Node.Render.Katex;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Render;

/// <summary>
/// HtmlSanitizeNode：JS 清理、CSS 作用域隔离、内嵌资源过滤与代码输出保护。
/// </summary>
public class HtmlSanitizeNodeTests
{
    private static RenderEnv CreateEnv(string html) =>
        new(html, new Mock<ITreeNodeSerializer>().Object, new Mock<IKVDataService>().Object);

    private static string Run(string html, Action<HtmlSanitizeNode>? configure = null,
        RenderEnv? env = null)
    {
        env ??= CreateEnv(html);
        var node = new HtmlSanitizeNode();
        configure?.Invoke(node);
        node.Execute(new RenderNodeExecutionContext(env));
        return env.GetContent();
    }

    private static string RenderMarkdown(string markdown, bool katexHtml = false)
    {
        var env = CreateEnv(markdown);
        var markdownNode = new MarkdownRenderNode
        {
            MathOutput = katexHtml ? MathOutputMode.KatexHtml : MathOutputMode.MathML
        };
        markdownNode.Execute(new RenderNodeExecutionContext(env));
        return env.GetContent();
    }

    // ------------------------------------------------------------------
    // JS / 危险内容清理
    // ------------------------------------------------------------------

    [Fact]
    public void ScriptTag_IsRemovedTogetherWithItsContent()
    {
        var result = Run("<p>before</p><script>alert('xss')</script><p>after</p>");

        result.Should().Be("<p>before</p><p>after</p>");
        result.Should().NotContain("alert");
    }

    [Fact]
    public void EventHandlerAttributes_AreRemoved()
    {
        var result = Run(
            "<img src=\"https://example.com/a.png\" onerror=\"alert(1)\" ONLOAD='steal()'>" +
            "<div onclick=\"evil()\">text</div><body onpageshow=\"x()\">body</body>");

        result.Should().NotContain("onerror");
        result.Should().NotContain("onload");
        result.Should().NotContain("onclick");
        result.Should().NotContain("onpageshow");
        result.Should().Contain("<img src=\"https://example.com/a.png\">");
        result.Should().Contain("<div>text</div>");
    }

    [Fact]
    public void JavascriptAndVbscriptUrls_AreRemoved()
    {
        var result = Run(
            "<a href=\"javascript:alert(1)\">bad</a>" +
            "<a href=\" JaVaScRiPt:alert(2)\">bad2</a>" +
            "<a href=\"java&#x09;script:alert(3)\">bad3</a>" +
            "<a href=\"vbscript:msgbox(1)\">bad4</a>" +
            "<a href=\"https://example.com\">ok</a>" +
            "<form action=\"javascript:alert(4)\"><button formaction=\"javascript:alert(5)\">go</button></form>");

        result.ToLowerInvariant().Should().NotContain("javascript:");
        result.Should().NotContain("vbscript:");
        result.Should().NotContain("alert");
        result.Should().Contain("<a href=\"https://example.com\">ok</a>");
        result.Should().Contain("<a>bad</a>");
    }

    [Fact]
    public void DangerousEmbeddedContent_IsRemoved()
    {
        var result = Run(
            "<iframe src=\"https://evil.example\" srcdoc=\"<script>alert(1)</script>\"></iframe>" +
            "<object data=\"x\"></object><embed src=\"x\"><base href=\"https://evil.example/\">" +
            "<link rel=\"stylesheet\" href=\"https://evil.example/x.css\">" +
            "<meta http-equiv=\"refresh\" content=\"0;url=javascript:alert(1)\">" +
            "<template><img src=x onerror=alert(1)></template><p>safe</p>");

        result.Should().Be("<p>safe</p>");
    }

    [Fact]
    public void InlineSvgScriptsAndEvents_AreRemoved()
    {
        var result = Run(
            "<svg viewBox=\"0 0 10 10\" onload=\"alert(1)\"><script>alert(2)</script>" +
            "<path d=\"M0 0 L10 10\" onclick=\"alert(3)\"></path></svg>");

        result.Should().NotContain("script");
        result.Should().NotContain("alert");
        result.Should().NotContain("onload");
        result.Should().NotContain("onclick");
        result.Should().Contain("<svg viewBox=\"0 0 10 10\">");
        result.Should().Contain("<path d=\"M0 0 L10 10\"></path>");
    }

    [Fact]
    public void CommentsAndUnsafeCssValues_AreRemoved()
    {
        var result = Run(
            "<!-- secret --><div style=\"color: red; background: url(javascript:alert(1)); " +
            "width: expression(alert(2)); behavior: url(x.htc); -moz-binding: url(x.xml)\">x</div>");

        result.Should().NotContain("<!--");
        result.Should().NotContain("javascript");
        result.Should().NotContain("expression");
        result.Should().NotContain("behavior");
        result.Should().NotContain("-moz-binding");
        result.Should().Contain("style=\"color: rgba(255, 0, 0, 1)\"");
    }

    // ------------------------------------------------------------------
    // CSS 隔离
    // ------------------------------------------------------------------

    [Fact]
    public void EmbeddedStylesheet_IsScopedToASingleMessageContainer()
    {
        var result = Run(
            "<style>.card > p { color: red } body { background: blue }</style>" +
            "<div class=\"card\"><p>hi</p></div>");

        var scopeId = ExtractScopeId(result);
        result.Should().StartWith($"<div class=\"html-sanitize-scope\" data-html-scope=\"{scopeId}\"");
        result.Should().Contain($"<style>[data-html-scope=\"{scopeId}\"] .card>p");
        result.Should().Contain($"\n[data-html-scope=\"{scopeId}\"] {{ background: rgba(0, 0, 255, 1) }}");
        result.Should().NotContain("@keyframes");
        result.Should().NotContain("body {");
        result.Should().EndWith("</div>");
    }

    [Fact]
    public void DifferentContent_GetsDifferentScopeIds()
    {
        var first = Run("<style>.a { color: red }</style><div class=\"a\">1</div>");
        var second = Run("<style>.a { color: blue }</style><div class=\"a\">2</div>");

        ExtractScopeId(first).Should().NotBe(ExtractScopeId(second));
    }

    [Fact]
    public void SameContent_IsDeterministic()
    {
        const string html = "<style>.a { color: red }</style><div class=\"a\">1</div>";

        Run(html).Should().Be(Run(html));
    }

    [Fact]
    public void RunningTwice_ProducesTheSameSingleScopedOutput()
    {
        const string html =
            "<style>@keyframes spin { from { opacity: 0 } to { opacity: 1 } }" +
            ".a { animation: spin 1s linear infinite } @media (min-width: 1px) { .a { color: red } }" +
            "</style><div class=\"a\" style=\"animation-name: spin; color: blue\">1</div>";

        var once = Run(html);
        var twice = Run(once);

        twice.Should().Be(once);
        Regex.Matches(twice, "html-sanitize-scope").Count.Should().Be(1);
        Regex.Matches(twice, @"\[data-html-scope=").Count.Should().Be(2);
    }

    [Fact]
    public void RootSelectors_AreMappedToTheScopeContainer()
    {
        var result = Run(
            "<style>:root { --accent: red } html { font-size: 12px } " +
            "body .item { color: var(--accent) }</style><p class=\"item\">x</p>");

        var scope = $"[data-html-scope=\"{ExtractScopeId(result)}\"]";
        result.Should().Contain($"{scope} {{ --accent: red }}");
        result.Should().Contain($"{scope} {{ font-size: 12px }}");
        result.Should().Contain($"{scope} .item {{ color: var(--accent) }}");
        result.Should().NotContain(":root");
    }

    [Fact]
    public void SiblingCombinatorSelectors_CannotEscapeTheScopeContainer()
    {
        var result = Run(
            "<style>+ .outside { color: red } ~ p { color: blue } body + .x { color: green }" +
            " .inside { color: black }</style><p class=\"outside\">o</p><div class=\"inside\">i</div>");

        result.Should().NotContain("+ .outside");
        result.Should().NotContain("~ p");
        result.Should().NotContain("+ .x");
        result.Should().Contain($"[data-html-scope=\"{ExtractScopeId(result)}\"] .inside");
    }

    [Fact]
    public void MediaSupportsContainerAndLayerRules_AreScopedRecursively()
    {
        var result = Run(
            "<style>@media (max-width: 600px) { .a { color: red } }" +
            "@supports (display: grid) { .b { display: grid } }" +
            "@container (min-width: 100px) { .c { color: blue } }" +
            "@layer theme { .d { color: green } }</style><div>content</div>");

        var scope = $"[data-html-scope=\"{ExtractScopeId(result)}\"]";
        result.Should().Contain($"@media (max-width: 600px)");
        result.Should().Contain($"{scope} .a {{");
        result.Should().Contain($"@supports (display: grid)");
        result.Should().Contain($"{scope} .b {{");
        result.Should().Contain($"@container (min-width: 100px)");
        result.Should().Contain($"{scope} .c {{");
        result.Should().Contain($"@layer hs-{ExtractScopeId(result)}-theme");
        result.Should().Contain($"{scope} .d {{");
    }

    [Fact]
    public void Keyframes_AreRenamedAndReferencesRewritten()
    {
        var result = Run(
            "<style>@keyframes spin { from { transform: rotate(0deg) } to { transform: rotate(1turn) } }" +
            ".spinner { animation: spin 1s linear infinite; animation-name: spin }</style>" +
            "<div class=\"spinner\" style=\"animation-name: spin\">x</div>");

        var scopeId = ExtractScopeId(result);
        var scopedKeyframes = $"hs-{scopeId}-k0";
        result.Should().Contain($"@keyframes {scopedKeyframes} {{");
        result.Should().Contain($"animation: 1s linear infinite {scopedKeyframes}");
        result.Should().Contain($"style=\"animation-name: {scopedKeyframes}\"");
        result.Should().NotContain("@keyframes spin");
    }

    [Fact]
    public void ImportFontFacePropertyAndLayerStatement_AreDropped()
    {
        var result = Run(
            "<style>@import url(https://evil.example/x.css);" +
            "@font-face { font-family: Evil; src: url(https://evil.example/f.woff) }" +
            "@property --x { syntax: '<color>'; inherits: true; initial-value: red }" +
            "@layer a, b; .ok { color: red }</style><p class=\"ok\">ok</p>");

        result.Should().NotContain("@import");
        result.Should().NotContain("@font-face");
        result.Should().NotContain("@property");
        result.Should().NotContain("@layer");
        result.Should().NotContain("evil.example");
        result.Should().Contain(".ok { color: rgba(255, 0, 0, 1) }");
    }

    [Fact]
    public void DangerousCssInStyleTag_IsRemoved()
    {
        var result = Run(
            "<style>.x { background: url(javascript:alert(1)); width: expression(alert(2)); color: red }</style>" +
            "<p class=\"x\">x</p>");

        result.Should().NotContain("javascript");
        result.Should().NotContain("expression");
        result.Should().Contain("color: rgba(255, 0, 0, 1)");
    }

    [Fact]
    public void StyleTagContainingClosingTag_DoesNotBreakOut()
    {
        var result = Run(
            "<style>.x::after { content: \"\\3c /style><script>alert(1)</script>\" }</style><p class=\"x\">x</p>");

        result.Should().NotContain("<script");
        result.Should().NotContain("alert(1)</script>");
        result.Should().Contain("<p class=\"x\">x</p>");
        CssScopeRewriter.SanitizeStyleText("</style><script>alert(1)</script>")
            .Should().Be("<\\/style><script>alert(1)</script>");
    }

    [Fact]
    public void StyleTag_CanBeDisabled()
    {
        var result = Run(
            "<style>.x { color: red }</style><p class=\"x\">x</p>",
            n => n.AllowStyleTags = false);

        result.Should().Be("<p class=\"x\">x</p>");
        result.Should().NotContain("html-sanitize-scope");
    }

    [Fact]
    public void InlineStyles_CanBeDisabled()
    {
        var result = Run(
            "<p style=\"color: red\">x</p>",
            n => n.AllowInlineStyles = false);

        result.Should().Be("<p>x</p>");
    }

    // ------------------------------------------------------------------
    // 内嵌图片 URL
    // ------------------------------------------------------------------

    [Fact]
    public void RasterDataImages_ArePreserved()
    {
        const string png = "data:image/png;base64,iVBORw0KGgo=";
        var result = Run($"<img src=\"{png}\" alt=\"a\"><p style=\"background: url({png})\">x</p>");

        result.Should().Contain($"src=\"{png}\"");
        result.Should().Contain("url(&quot;data:image/png;base64,iVBORw0KGgo=&quot;)");
    }

    [Fact]
    public void SvgAndHtmlDataUrls_AreRejected()
    {
        var result = Run(
            "<img src=\"data:image/svg+xml;base64,PHN2Zz48c2NyaXB0PmFsZXJ0KDEpPC9zY3JpcHQ+PC9zdmc+\" alt=\"svg\">" +
            "<a href=\"data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==\">html</a>" +
            "<img src=\"data:image/png;base64,iVBORw0KGgo=\" alt=\"png\">");

        result.Should().Contain("alt=\"svg\"");
        result.Should().Contain("<a>html</a>");
        result.Should().NotContain("svg+xml");
        result.Should().NotContain("text/html");
        result.Should().Contain("alt=\"png\"");
        result.Should().Contain("src=\"data:image/png;base64,iVBORw0KGgo=\"");
    }

    [Fact]
    public void DataImages_CanBeDisabled()
    {
        var result = Run(
            "<img src=\"data:image/png;base64,iVBORw0KGgo=\" alt=\"png\">",
            n => n.AllowDataImages = false);

        result.Should().Be("<img alt=\"png\">");
    }

    [Fact]
    public void Srcset_IsDroppedByTheDefaultAttributePolicy()
    {
        var result = Run(
            "<img src=\"https://example.com/a.png\" " +
            "srcset=\"data:image/png;base64,iVBORw0KGgo= 1x, data:image/svg+xml;base64,PHN2Zz4= 2x, " +
            "data:text/html;base64,PHNjcmlwdD4= 3x, https://example.com/b.png 4x\" alt=\"a\">");

        result.Should().Be("<img src=\"https://example.com/a.png\" alt=\"a\">");
        result.Should().NotContain("svg+xml");
        result.Should().NotContain("text/html");
    }

    // ------------------------------------------------------------------
    // 代码输出保护
    // ------------------------------------------------------------------

    [Fact]
    public void FencedCodeBlock_ShowingScriptTag_IsPreservedVerbatim()
    {
        var markdown = "```html\n<script>alert('xss')</script>\n```";
        var rendered = RenderMarkdown(markdown);

        var result = Run(rendered);

        result.Should().Contain("<pre><code class=\"language-html\">&lt;script&gt;alert('xss')&lt;/script&gt;");
        result.Should().NotContain("<script>alert");
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<style>body { display: none }</style>")]
    [InlineData("&lt;svg onload=alert(1)&gt;&lt;/svg&gt;")]
    [InlineData("if (a < b && c > d) { x = \"<b>bold</b>\"; }")]
    [InlineData("   indented\t\r\n\tcode   ")]
    [InlineData("</code></pre><script>alert(1)</script>")]
    public void CodeOutput_WithDangerousLookingText_IsNotAltered(string code)
    {
        var encoded = System.Net.WebUtility.HtmlEncode(code);
        var html = $"<pre><code class=\"language-test\">{encoded}</code></pre>";

        var result = Run(html);

        result.Should().Be(html);
    }

    [Fact]
    public void InlineCode_IsPreservedVerbatim()
    {
        var rendered = RenderMarkdown("inline `<img src=x onerror=alert(1)>` and `$x$`");
        rendered.Should().Contain("<code>&lt;img src=x onerror=alert(1)&gt;</code>");

        var result = Run(rendered);

        result.Should().Contain("<code>&lt;img src=x onerror=alert(1)&gt;</code>");
        result.Should().Contain("<code>$x$</code>");
        result.Should().NotContain("<img");
    }

    [Fact]
    public void HighlightedCodeSpans_ArePreservedVerbatim()
    {
        var env = CreateEnv("```python\ndef greet(name):\n    return f\"<script>{name}</script>\"\n```");
        var context = new RenderNodeExecutionContext(env);
        new MarkdownRenderNode().Execute(context);
        var afterMarkdown = env.GetContent();
        new HtmlSanitizeNode().Execute(context);
        var afterSanitize = env.GetContent();
        new CodeHighlightNode().Execute(context);
        var highlighted = env.GetContent();

        highlighted.Should().Contain("hljs-keyword");
        highlighted.Should().Contain("&lt;script&gt;");
        afterSanitize.Should().Be(afterMarkdown);
    }

    [Fact]
    public void HighlightedCode_IsStillPreservedWhenSanitizerIsPlacedAfterHighlight()
    {
        var env = CreateEnv("```csharp\nvar path = \"<style>body{display:none}</style>\"; // <img onerror=1>\n```");
        var context = new RenderNodeExecutionContext(env);
        new MarkdownRenderNode().Execute(context);
        new CodeHighlightNode().Execute(context);
        var highlighted = env.GetContent();
        highlighted.Should().Contain("hljs-");

        new HtmlSanitizeNode().Execute(context);

        env.GetContent().Should().Be(highlighted);
        env.GetContent().Should().Contain("&lt;style&gt;");
        env.GetContent().Should().Contain("&lt;img onerror=1&gt;");
    }

    [Fact]
    public void RealScriptInsideCodeTag_IsRemovedButCodeElementStays()
    {
        var result = Run("<p>before</p><code><script>alert(1)</script>safe</code><p>after</p>");

        result.Should().Be("<p>before</p><code>safe</code><p>after</p>");
        result.Should().NotContain("alert");
    }

    [Fact]
    public void CodeBlock_IsStillAvailableForSvgRenderNodeAfterSanitize()
    {
        var markdown = "```svg\n<svg viewBox=\"0 0 1 1\"><rect width=\"1\" height=\"1\" /></svg>\n```";
        var env = CreateEnv(markdown);
        var context = new RenderNodeExecutionContext(env);
        new MarkdownRenderNode().Execute(context);
        new HtmlSanitizeNode().Execute(context);
        new SvgRenderNode().Execute(context);

        var html = env.GetContent();
        html.Should().Contain("class=\"svg-render\"");
        html.Should().Contain("data:image/svg+xml;base64,");
        html.Should().NotContain("<pre");
    }

    // ------------------------------------------------------------------
    // 与 Markdown / 数学公式 / 表格协作
    // ------------------------------------------------------------------

    [Fact]
    public void CleanHtml_IsUnchangedAndDoesNotRecordChange()
    {
        const string html = "<p>Hello <strong>world</strong></p>";
        var env = CreateEnv(html);

        var result = Run(html, env: env);

        result.Should().Be(html);
        env.ChangeLog.Should().BeEmpty();
    }

    [Fact]
    public void SanitizedContent_RecordsChangeLog()
    {
        var env = CreateEnv("<p onclick=\"x\">hello</p>");

        var result = Run("<p onclick=\"x\">hello</p>", env: env);

        result.Should().Be("<p>hello</p>");
        env.ChangeLog.Should().ContainSingle();
        env.ChangeLog[0].NodeType.Should().Be(nameof(HtmlSanitizeNode));
        env.ChangeLog[0].After.Should().Be("<p>hello</p>");
    }

    [Fact]
    public void MathMlFormulas_SurviveSanitization()
    {
        var rendered = RenderMarkdown("欧拉恒等式 $e^{i\\pi}+1=0$ 与 $$\\frac{1}{2}$$");
        rendered.Should().Contain("<math");

        var result = Run(rendered);

        result.Should().Contain("<math");
        result.Should().Contain("<mi>");
        result.Should().Contain("<annotation encoding=\"application/x-tex\">");
        result.Should().Contain("<mfrac>");
        result.Should().NotContain("&lt;math");
    }

    [Fact]
    public void KatexHtmlFormulas_SurviveSanitization()
    {
        var rendered = RenderMarkdown("$\\sqrt{x^2+1}$ 与 $\\overbrace{a+b}$", katexHtml: true);
        rendered.Should().Contain("class=\"katex\"");

        var result = Run(rendered);

        result.Should().Contain("class=\"katex\"");
        result.Should().Contain("<math");
        result.Should().Contain("<svg");
        result.Should().Contain("<path");
        result.Should().Contain("aria-hidden=\"true\"");
    }

    [Fact]
    public void PipeTables_SurviveSanitization()
    {
        var rendered = RenderMarkdown("| a | b |\n| :--- | ---: |\n| 1 | 2 |");
        rendered.Should().Contain("chat-table-scroll");

        var result = Run(rendered);

        result.Should().Contain("<div class=\"chat-table-scroll\">");
        result.Should().Contain("<table>");
        result.Should().Contain("text-align: left");
        result.Should().Contain("text-align: right");
    }

    private static string ExtractScopeId(string html)
    {
        var match = Regex.Match(html, "data-html-scope=\"([0-9a-f]+)\"");
        match.Success.Should().BeTrue($"expected a scope wrapper in: {html}");
        return match.Groups[1].Value;
    }
}
