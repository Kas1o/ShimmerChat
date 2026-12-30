using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    /// <summary>
    /// 清理渲染管线里的 HTML 内容，并隔离内嵌 CSS 与脚本。
    ///
    /// 必须排在 Markdown 渲染之后、SVG 直出 / 代码高亮 / 代码块工具条之前：
    /// 清理的是模型产出的 HTML，而代码块里的源码文本（含 &lt;script&gt; 示例）会被原样
    /// 保留，不会被当成可执行标签删除。节点是幂等的安全边界：清理后的输出可安全交给
    /// 后续节点继续处理。
    /// </summary>
    [NodeInfo("node.html_sanitize",
        Icon = "🛡️",
        Color = "var(--node-config)",
        CategoryKeys = ["category.render"],
        DescriptionKey = "node.html_sanitize.desc")]
    public class HtmlSanitizeNode : IRenderModifierNode
    {
        /// <summary>是否允许并隔离内嵌 &lt;style&gt; 样式表（默认开启）。</summary>
        [NodeProperty("prop.html_sanitize.allow_style_tags",
            HintKey = "prop.html_sanitize.allow_style_tags.hint", Order = 10)]
        public bool AllowStyleTags { get; set; } = true;

        /// <summary>是否允许元素上的 style 属性（通过 HTML 清理白名单过滤）。</summary>
        [NodeProperty("prop.html_sanitize.allow_inline_styles",
            HintKey = "prop.html_sanitize.allow_inline_styles.hint", Order = 20)]
        public bool AllowInlineStyles { get; set; } = true;

        /// <summary>是否允许 data:image 内嵌位图（只放行常见位图格式，SVG data URL 仍会被拒绝）。</summary>
        [NodeProperty("prop.html_sanitize.allow_data_images",
            HintKey = "prop.html_sanitize.allow_data_images.hint", Order = 30)]
        public bool AllowDataImages { get; set; } = true;

        public void Execute(RenderNodeExecutionContext context)
        {
            var html = context.Env.GetContent();
            if (string.IsNullOrEmpty(html))
                return;

            var config = new HtmlSanitizeConfig(AllowStyleTags, AllowInlineStyles, AllowDataImages);
            var result = HtmlContentSanitizer.Sanitize(html, config);
            if (string.Equals(result, html, StringComparison.Ordinal))
                return;

            context.Env.UpdateContent(result, context.CurrentNodeName ?? GetType().Name, GetType().Name);
        }
    }
}
