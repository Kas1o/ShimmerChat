using System.Collections.Concurrent;
using Markdig;
using ShimmerChatBuiltin.Misc.Node.Render.Katex;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    /// <summary>
    /// 将 Markdown 文本渲染为 HTML。作为渲染管线中的节点，用户可配置 Markdig 扩展与公式渲染。
    /// </summary>
    [NodeInfo("node.markdown_render",
        Icon = "⬇",
        Color = "var(--node-api)",
        CategoryKeys = ["category.render"],
        DescriptionKey = "node.markdown_render.desc")]
    public class MarkdownRenderNode : IRenderModifierNode
    {
        private static readonly ConcurrentDictionary<PipelineKey, MarkdownPipeline> Pipelines = new();



        [NodeProperty("prop.markdown.pipe_tables", HintKey = "prop.markdown.pipe_tables.hint", Order = 10)]
        public bool EnablePipeTables { get; set; } = true;

        [NodeProperty("prop.markdown.enable_math", HintKey = "prop.markdown.enable_math.hint", Order = 20)]
        public bool EnableMath { get; set; } = true;

        [NodeProperty("prop.markdown.math_output", HintKey = "prop.markdown.math_output.hint", Order = 30)]
        public MathOutputMode MathOutput { get; set; } = MathOutputMode.MathML;

        [NodeProperty("prop.markdown.max_nesting_depth", HintKey = "prop.markdown.max_nesting_depth.hint", Order = 40)]
        public int MaximumNestingDepth { get; set; } = 128;

        public void Execute(RenderNodeExecutionContext context)
        {
            var content = context.Env.GetContent();
            if (string.IsNullOrEmpty(content))
                return;

            if (MaximumNestingDepth <= 0)
            {
                var localKey = "node_err.markdown_invalid_max_nesting_depth";
                var message = context.Env.Loc?.Format(localKey, MaximumNestingDepth);
                if (string.IsNullOrWhiteSpace(message) || message == localKey)
                    message = $"Markdown render: maximum nesting depth must be greater than zero (got {MaximumNestingDepth}).";
                throw new RenderNodeException(
                    NodeErrorCodes.ParameterError, message, context.CurrentNodeId, context.CurrentNodeName);
            }

            var html = Markdown.ToHtml(content, GetPipeline());
            context.Env.UpdateContent(html, context.CurrentNodeName ?? GetType().Name, GetType().Name);
        }

        private MarkdownPipeline GetPipeline()
        {
            var key = new PipelineKey(EnablePipeTables, EnableMath, MathOutput, MaximumNestingDepth);
            return Pipelines.GetOrAdd(key, static k =>
            {
                var builder = new MarkdownPipelineBuilder
                {
                    MaximumNestingDepth = k.MaximumNestingDepth
                };
                if (k.PipeTables)
                {
                    builder.UsePipeTables();
                    builder.Extensions.Add(new PipeTableDepthGuardExtension());
                    builder.Extensions.Add(new TableScrollMarkdownExtension());
                }
                if (k.Math)
                    builder.UseKatexMath(new KatexMathRenderer(k.MathOutput));
                return builder.Build();
            });
        }

        private readonly record struct PipelineKey(bool PipeTables, bool Math, MathOutputMode MathOutput, int MaximumNestingDepth);
    }
}
