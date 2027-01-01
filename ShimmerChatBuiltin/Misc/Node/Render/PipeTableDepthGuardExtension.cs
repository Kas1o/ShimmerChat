using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Renderers;
using Markdig.Syntax.Inlines;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    /// <summary>
    /// 缓解 Markdig 1.6–1.8 的管道表格深度保护误报。
    ///
    /// Markdig 1.x 把管道表格的单元格改成了扁平结构，但整张表格仍作为同一个段落的行内流解析：
    /// 每个 <c>**</c> / <c>*</c> 等强调分隔符在后处理前都会成为未闭合的嵌套容器。大表格里
    /// 只要大量单元格带格式（例如每格都是 <c>**bold**</c>），解析期就会撞上写死的
    /// <c>LargeDepthLimit = 10240</c>（<see cref="MarkdownPipeline.MaximumNestingDepth"/> 管不到它），
    /// 抛出「Markdown elements in the input are too deeply nested」。
    ///
    /// 这里在嵌套开放容器接近该内部上限前，让表格边界（管道符与换行）直接挂到根节点。
    /// 表格边界本来就优先于跨单元格的强调，Markdig 的后处理随后会把仍嵌套的旧边界提升到根层；
    /// 普通大小的文档（嵌套深度远小于阈值）输出与原解析器完全一致。
    /// </summary>
    internal sealed class PipeTableDepthGuardExtension : IMarkdownExtension
    {
        /// <summary>
        /// 触发边界改挂的开放容器深度。远低于 Markdig 写死的 10240，给后续解析与后处理留出余量。
        /// </summary>
        internal const int BoundaryResetDepth = 1024;

        public void Setup(MarkdownPipelineBuilder pipeline)
        {
            var inlineParsers = pipeline.InlineParsers;
            var parserIndex = -1;
            for (var i = 0; i < inlineParsers.Count; i++)
            {
                // 只替换 Markdig 自带的原始解析器，避免重复安装时递归包装。
                if (inlineParsers[i].GetType() == typeof(PipeTableParser))
                {
                    parserIndex = i;
                    break;
                }
            }

            if (parserIndex < 0)
            {
                throw new InvalidOperationException(
                    $"{nameof(PipeTableDepthGuardExtension)} must be registered after {nameof(PipeTableExtension)}.");
            }

            var lineBreakParser = inlineParsers.FindExact<LineBreakInlineParser>()
                ?? throw new InvalidOperationException(
                    $"{nameof(PipeTableDepthGuardExtension)} requires {nameof(LineBreakInlineParser)} in the pipeline.");

            var original = (PipeTableParser)inlineParsers[parserIndex];
            inlineParsers[parserIndex] = new DepthGuardPipeTableParser(lineBreakParser, original.Options);
        }

        public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
        {
        }

        private sealed class DepthGuardPipeTableParser : PipeTableParser
        {
            public DepthGuardPipeTableParser(LineBreakInlineParser lineBreakParser, PipeTableOptions options)
                : base(lineBreakParser, options)
            {
            }

            public override bool Match(InlineProcessor processor, ref StringSlice slice)
            {
                var matched = base.Match(processor, ref slice);
                if (!matched || processor.Root is not { } root)
                    return matched;

                // 只有表格解析器自己产出的边界才会在这里出现；普通文本的强调沿用 Markdig 原逻辑。
                var boundary = processor.Inline;
                if ((boundary is not PipeTableDelimiterInline && boundary is not LineBreakInline)
                    || boundary.Parent is not null)
                {
                    return matched;
                }

                var depth = 0;
                for (Inline? current = root.LastChild;
                     current is ContainerInline { IsClosed: false };
                     current = ((ContainerInline)current).LastChild)
                {
                    depth++;
                    if (depth < BoundaryResetDepth)
                        continue;

                    // 与 InlineProcessor 自己挂载根级子节点时保持一致，随后解析器不会再把它塞回深层。
                    if (root.Span.IsEmpty)
                        root.Span = boundary.Span;
                    root.Span.End = boundary.Span.End;
                    root.AppendChild(boundary);
                    break;
                }

                return matched;
            }
        }
    }
}
