using SharperLLM.Util;
using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;
using System.Text;

namespace ShimmerChatBuiltin.Fragments
{
    public enum MergeTargetRole
    {
        System,
        User,
        Assistant
    }

    [NodeInfo("node.merge_fragments", Icon = "🔗", Color = "var(--node-prompt)", CategoryKeys = ["category.content", "category.fragment"], DescriptionKey = "node.merge_fragments.desc")]
    public class MergeFragmentsNode : IPreGenerationNode
    {
        internal const string DefaultScribanTemplate =
            "{{ for fragment in fragments }}>>>{{ fragment.role }}:\n{{ fragment.content }}\n{{ end }}";

        [NodeProperty("prop.merge_fragments.target_role", HintKey = "prop.merge_fragments.target_role.hint")]
        public MergeTargetRole TargetRole { get; set; } = MergeTargetRole.System;

        /// <summary>是否用 Scriban 模板生成合并后的文本；关闭时保留旧的硬编码格式。</summary>
        [NodeProperty("prop.merge_fragments.use_scriban", HintKey = "prop.merge_fragments.use_scriban.hint")]
        public bool UseScriban { get; set; }

        /// <summary>Scriban 模板。可用变量：fragments（index / role / content）、count、target_role。</summary>
        [NodeProperty("prop.merge_fragments.template", HintKey = "prop.merge_fragments.template.hint", MultiLine = true)]
        public string Template { get; set; } = DefaultScribanTemplate;

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var fragments = context.Env.Transient.Fragments;
            if (fragments.Count == 0)
                return Task.FromResult(NodeResult.SuccessResult());

            string mergedContent;
            if (UseScriban)
            {
                var items = ScribanPromptRenderer.CreateArray(fragments.Select((segment, index) =>
                    (object?)ScribanPromptRenderer.CreateObject(
                        ("index", index),
                        ("role", segment.From.ToString()),
                        ("content", segment.Message.Content ?? string.Empty))));
                var nodeModel = ScribanPromptRenderer.CreateModel(
                    ("fragments", items),
                    ("count", items.Count),
                    ("target_role", TargetRole.ToString().ToLowerInvariant()));
                var model = ScribanExecutionContext.CreatePreModel(context, nodeModel);
                var rendered = ScribanPromptRenderer.Render(Template, model);
                if (!rendered.Success)
                {
                    return Task.FromResult(NodeResult.Failure(
                        NodeErrorCodes.TemplateRenderError,
                        context.Env.Persistent.LocService.Format("node_err.template_render_failed", rendered.ErrorText),
                        rendered.Details));
                }

                mergedContent = rendered.Text ?? string.Empty;
            }
            else
            {
                var sb = new StringBuilder();
                foreach (var seg in fragments)
                {
                    sb.AppendLine(">>>" + seg.From.ToString() + ":");
                    sb.AppendLine(seg.Message.Content);
                }

                mergedContent = sb.ToString();
            }

            var from = TargetRole switch
            {
                MergeTargetRole.System => PromptBuilder.From.system,
                MergeTargetRole.User => PromptBuilder.From.user,
                MergeTargetRole.Assistant => PromptBuilder.From.assistant,
                _ => PromptBuilder.From.system
            };

            fragments.Clear();
            fragments.Add(new ContextSegment
            {
                Message = new ChatMessage { Content = mergedContent },
                From = from
            });

            return Task.FromResult(NodeResult.SuccessResult());
        }
    }
}
