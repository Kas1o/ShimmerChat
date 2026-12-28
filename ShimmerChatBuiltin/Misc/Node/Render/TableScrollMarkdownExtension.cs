using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    /// <summary>
    /// 让 Markdown 表格输出独立的横向滚动容器。表格仍使用原生 table 布局语义，
    /// 由聊天界面的样式保证列最小宽度与行分割线，不再把列挤进气泡宽度里。
    /// </summary>
    public sealed class TableScrollMarkdownExtension : IMarkdownExtension
    {
        public void Setup(MarkdownPipelineBuilder pipeline)
        {
        }

        public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
        {
            if (renderer is not HtmlRenderer htmlRenderer)
                return;

            var renderers = htmlRenderer.ObjectRenderers;
            for (int i = 0; i < renderers.Count; i++)
            {
                if (renderers[i] is HtmlTableRenderer)
                    renderers[i] = new TableScrollHtmlRenderer();
            }
        }

        private sealed class TableScrollHtmlRenderer : HtmlTableRenderer
        {
            protected override void Write(HtmlRenderer renderer, Table table)
            {
                renderer.EnsureLine();
                renderer.Write("<div class=\"chat-table-scroll\">");
                base.Write(renderer, table);
                renderer.Write("</div>");
                renderer.EnsureLine();
            }
        }
    }
}
