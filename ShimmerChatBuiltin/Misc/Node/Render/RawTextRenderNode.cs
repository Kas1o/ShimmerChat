using System.Net;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    /// <summary>
    /// 把内容当作原始纯文本渲染：只做 HTML 转义，按字面原样显示。
    ///
    /// 与 <see cref="MarkdownRenderNode"/> 相反，不解析 Markdown，也不把内容当成 HTML。
    /// 思维链等未经标记渲染的模型原文可能包含代码片段（如 Rust 泛型 <c>&lt;T: Ord&gt;</c>、
    /// 比较运算 <c>a &lt; b</c>），若直接交给 HTML 解析器会被误认成标签并吞掉后续文本；
    /// 先经本节点转义，下游清理器与浏览器看到的都只是文本。
    /// </summary>
    [NodeInfo("node.raw_text_render",
        Icon = "📄",
        Color = "var(--node-api)",
        CategoryKeys = ["category.render"],
        DescriptionKey = "node.raw_text_render.desc")]
    public class RawTextRenderNode : IRenderModifierNode
    {
        public void Execute(RenderNodeExecutionContext context)
        {
            var content = context.Env.GetContent();
            if (string.IsNullOrEmpty(content))
                return;

            var escaped = WebUtility.HtmlEncode(content);
            if (string.Equals(escaped, content, StringComparison.Ordinal))
                return;

            context.Env.UpdateContent(escaped, context.CurrentNodeName ?? GetType().Name, GetType().Name);
        }
    }
}
