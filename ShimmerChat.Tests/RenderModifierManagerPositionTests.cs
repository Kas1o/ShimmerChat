using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ShimmerChat.Singletons;
using ShimmerChatBuiltin.Misc.Node.Render;
using ShimmerChatBuiltin.NodeBasic.Render;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 渲染位置贯穿渲染管线：默认预设只对正文做 Markdown 渲染，思维链原样通过；
/// 自定义树里的节点也能从执行上下文读到位置。
/// </summary>
public class RenderModifierManagerPositionTests
{
    public sealed class CapturingRenderNode : IRenderModifierNode
    {
        public static RenderPosition? LastPosition;

        public void Execute(RenderNodeExecutionContext context)
            => LastPosition = context.Position;
    }

    private static (RenderModifierManager Manager, RenderModifierNodeSerializer Serializer, IKVDataService KV) Build()
    {
        var pluginLoader = new Mock<IPluginLoaderService>();
        pluginLoader
            .Setup(p => p.GetImplementingTypes(typeof(IRenderModifierNode)))
            .Returns([
                typeof(RenderSequenceNode), typeof(RenderCallNode), typeof(RenderIfNode),
                typeof(MarkdownRenderNode), typeof(RawTextRenderNode), typeof(HtmlSanitizeNode),
                typeof(CapturingRenderNode)
            ]);

        var serializer = new RenderModifierNodeSerializer(
            pluginLoader.Object,
            NullLogger<RenderModifierNodeSerializer>.Instance);

        var store = new Dictionary<(string, string), string>();
        var kv = new Mock<IKVDataService>();
        kv.Setup(k => k.Read(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string space, string key) =>
                store.TryGetValue((space, key), out var value) ? value : null);
        kv.Setup(k => k.Write(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string space, string key, string value) => store[(space, key)] = value);

        var manager = new RenderModifierManager(
            serializer,
            kv.Object,
            Mock.Of<ILocService>(),
            NullLogger<RenderModifierManager>.Instance);

        return (manager, serializer, kv.Object);
    }

    [Fact]
    public void DefaultPreset_MarkdownRendersBodyOnly()
    {
        var (manager, _, _) = Build();

        var (body, bodyLog) = manager.RenderWithLog(null, "**bold**", null,
            allowCacheWrites: true, RenderPosition.Body);
        var (thinking, thinkingLog) = manager.RenderWithLog(null, "**bold**", null,
            allowCacheWrites: true, RenderPosition.Thinking);

        body.Should().Contain("<strong>bold</strong>");
        bodyLog.Should().NotBeEmpty();

        thinking.Should().Be("**bold**");
        thinkingLog.Should().BeEmpty();
    }

    [Fact]
    public void DefaultPreset_SanitizesBodyHtmlAndEscapesThinkingHtml()
    {
        var (manager, _, _) = Build();
        const string payload =
            "<img src=\"https://example.com/a.png\" onerror=\"alert(1)\">" +
            "<script>alert(2)</script><p>safe</p>";

        var (body, _) = manager.RenderWithLog(null, payload, null,
            allowCacheWrites: true, RenderPosition.Body);
        var (thinking, _) = manager.RenderWithLog(null, payload, null,
            allowCacheWrites: true, RenderPosition.Thinking);

        body.Should().NotContain("onerror");
        body.Should().NotContain("<script");
        body.Should().Contain("<p>safe</p>");

        // 思维链是纯文本：原始 HTML 只能按字面显示，不能成为活动标签。
        thinking.Should().NotContain("<img");
        thinking.Should().NotContain("<script");
        thinking.Should().NotContain("<p>safe</p>");
        thinking.Should().Contain("&lt;img");
        WebUtility.HtmlDecode(thinking).Should().Be(payload);
        // 思维链不做 Markdown 渲染。
        thinking.Should().NotContain("<strong>");
    }

    [Fact]
    public void DefaultPreset_ThinkingWithRustGenerics_IsEscapedInsteadOfTruncated()
    {
        var (manager, _, _) = Build();
        const string raw =
            "Now let me look at this code's `merge`:\n```rust\n" +
            "fn merge<T: Ord>(v: &mut [T], mid: usize) {\n" +
            "    // Sort the blocks on their anchor elements, while\n" +
            "    let hidden_tail = 42;\n}\n```";

        var (thinking, _) = manager.RenderWithLog(null, raw, null,
            allowCacheWrites: true, RenderPosition.Thinking);

        thinking.Should().Contain("fn merge&lt;T: Ord&gt;(v: &amp;mut [T], mid: usize) {");
        thinking.Should().Contain("// Sort the blocks on their anchor elements, while");
        thinking.Should().Contain("let hidden_tail = 42;");
        thinking.Should().NotContain("<T:");
        WebUtility.HtmlDecode(thinking).Should().Be(raw);
    }

    [Fact]
    public void DefaultPreset_IsolatesCssInBody()
    {
        var (manager, _, _) = Build();

        var (body, _) = manager.RenderWithLog(null,
            "<style>body { display: none } .card { color: red }</style><div class=\"card\">x</div>",
            null, allowCacheWrites: true, RenderPosition.Body);

        body.Should().Contain("data-html-scope=\"");
        body.Should().Contain("html-sanitize-scope");
        body.Should().Contain("[data-html-scope=\"");
        body.Should().NotContain("body { display: none }");
    }

    [Fact]
    public void AgentTree_ReceivesRequestedPosition()
    {
        var (manager, serializer, _) = Build();
        var agent = Agent.Create("Agent", "intro");
        agent.RenderModifierTreeJson = serializer.Serialize(
            new RenderModifierNodeWrapper(new CapturingRenderNode(), "root"));

        CapturingRenderNode.LastPosition = null;
        manager.RenderWithLog(agent, "hello", null, allowCacheWrites: true, RenderPosition.Thinking);

        CapturingRenderNode.LastPosition.Should().Be(RenderPosition.Thinking);
    }
}
