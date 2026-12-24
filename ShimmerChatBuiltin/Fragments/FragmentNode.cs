using SharperLLM.Util;
using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Fragments
{
    /// <summary>
    /// 向 TransientEnv.Fragments 末尾追加 ContextSegment
    /// </summary>
    [NodeInfo("node.fragment", Icon = "▤", Color = "var(--node-fragment)", CategoryKeys = ["category.content", "category.fragment"])]
    public class FragmentNode : IPreGenerationNode
    {

        /// <summary>
        /// 片段内容
        /// </summary>
        [NodeProperty("prop.fragment.content", HintKey = "prop.fragment.content.hint", MultiLine = true)]
        public string Content { get; set; } = "";

        /// <summary>是否将 Content 作为 Scriban 模板渲染；默认关闭以保持旧预设原样发送。</summary>
        [NodeProperty("prop.fragment.use_scriban", HintKey = "prop.fragment.use_scriban.hint")]
        public bool UseScriban { get; set; }

        /// <summary>
        /// 片段角色 (system / user / assistant)
        /// </summary>
        [NodeProperty("prop.fragment.role", HintKey = "prop.fragment.role.hint")]
        public PromptBuilder.From From { get; set; } = PromptBuilder.From.system;

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var content = Content;
            if (UseScriban)
            {
                var rendered = ScribanPromptRenderer.Render(
                    Content, ScribanExecutionContext.CreatePreModel(context));
                if (!rendered.Success)
                {
                    return Task.FromResult(NodeResult.Failure(
                        NodeErrorCodes.TemplateRenderError,
                        context.Env.Persistent.LocService.Format("node_err.template_render_failed", rendered.ErrorText),
                        rendered.Details));
                }

                content = rendered.Text ?? string.Empty;
            }

            context.Env.Transient.Fragments.Add(new ContextSegment
            {
                SourceType = typeof(FragmentNode),
                Message = new ChatMessage { Content = content },
                From = From
            });

            return Task.FromResult(NodeResult.SuccessResult());
        }
    }
}
