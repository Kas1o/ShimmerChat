using SharperLLM.Util;
using ShimmerChatLib.Compaction;
using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Compaction
{
    /// <summary>
    /// 前生成 compact 消费节点：在 <c>Append Chat Messages</c> 之后，用最新 compact 锚点
    /// 替换被压缩的历史前缀。只处理片段上的来源标记，不重新读取 Chat，也不解析图像或
    /// 悬空工具调用（这些仍由 AppendChatMessagesNode 统一负责）。
    /// <para>
    /// 锚点之前的所有消息和锚点自身都会被移除，compact 文本插入它们原来的位置；
    /// 锚点之后的消息与所有非聊天片段保持原位置。没有 compact 锚点时节点为空操作。
    /// </para>
    /// </summary>
    [NodeInfo("node.apply_compact", Icon = "🧩", Color = "var(--node-fragment)",
        CategoryKeys = ["category.content", "category.fragment"],
        DescriptionKey = "node.apply_compact.desc")]
    public class ApplyCompactNode : IPreGenerationNode
    {
        internal const string DefaultScribanTemplate = "{{ summary }}";
        public const string CompactAppliedKey = "compact_applied";
        public const string CompactSourceKey = "compact_source";
        public const string CompactHashKey = "compact_hash";
        public const string CompressedCountKey = "compressed_count";
        public const string CompactAnchorMessageIdKey = "compact_anchor_message_id";

        [NodeProperty("prop.apply_compact.compact_role",
            HintKey = "prop.apply_compact.compact_role.hint", Order = 10)]
        public PromptBuilder.From CompactRole { get; set; } = PromptBuilder.From.system;

        [NodeProperty("prop.apply_compact.verify_hash",
            HintKey = "prop.apply_compact.verify_hash.hint", Order = 11)]
        public bool VerifyHash { get; set; } = true;

        /// <summary>是否用 Scriban 模板包装注入的摘要；关闭时原样注入摘要文本。</summary>
        [NodeProperty("prop.apply_compact.use_scriban",
            HintKey = "prop.apply_compact.use_scriban.hint", Order = 12)]
        public bool UseScriban { get; set; }

        /// <summary>
        /// Scriban 模板。可用变量：summary、source、hash、compressed_count、
        /// compressed_through_message_id、created_at_utc、anchor_message_id。
        /// </summary>
        [NodeProperty("prop.apply_compact.template",
            HintKey = "prop.apply_compact.template.hint", Order = 13, MultiLine = true)]
        public string Template { get; set; } = DefaultScribanTemplate;

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var env = context.Env;
            var loc = env.Persistent.LocService;

            if (CompactRole == PromptBuilder.From.tool_result)
            {
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.compact_role_tool_result"],
                    "tool_result requires a matching tool_call id; choose system, user or assistant."));
            }

            var messages = env.Persistent.Chat.Messages.ToList();
            if (!CompactHistory.TryFindLatest(messages, out var anchor, out var findError))
            {
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.ParseError,
                    loc["node_err.compact_data_invalid"],
                    findError));
            }

            if (anchor == null)
                return Task.FromResult(NodeResult.SuccessResult());

            if (VerifyHash && !CompactHistory.Verify(anchor, messages, out var verifyError))
            {
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.CompactHashMismatch,
                    loc["node_err.compact_hash_mismatch"],
                    verifyError));
            }

            // 锚点及其之前的消息都属于被替换区域；锚点正文不进入上下文
            var compressedIds = messages
                .Take(anchor.Index + 1)
                .Select(message => message.Id)
                .ToHashSet();

            var fragments = env.Transient.Fragments;
            var firstRemovedIndex = -1;
            for (int i = 0; i < fragments.Count; i++)
            {
                if (IsCompressedFragment(fragments[i], compressedIds))
                {
                    firstRemovedIndex = i;
                    break;
                }
            }

            if (firstRemovedIndex < 0)
            {
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    loc["node_err.compact_no_anchor_fragments"],
                    "ApplyCompactNode must run after AppendChatMessagesNode for a chat that has a compact anchor."));
            }

            var injectedContent = anchor.Data.Text;
            if (UseScriban)
            {
                var rendered = RenderSummary(anchor.Data, anchor.Message.Id, Template, context);
                if (!rendered.Success)
                {
                    return Task.FromResult(NodeResult.Failure(
                        NodeErrorCodes.TemplateRenderError,
                        loc.Format("node_err.template_render_failed", rendered.ErrorText),
                        rendered.Details));
                }

                injectedContent = rendered.Text ?? string.Empty;
            }

            var rebuilt = new List<ContextSegment>(fragments.Count + 1);
            for (int i = 0; i < fragments.Count; i++)
            {
                if (i == firstRemovedIndex)
                {
                    rebuilt.Add(new ContextSegment
                    {
                        Message = new ChatMessage { Content = injectedContent },
                        From = CompactRole,
                        SourceType = typeof(ApplyCompactNode),
                        Metadata = new Dictionary<string, object>
                        {
                            [CompactAppliedKey] = true,
                            [CompactSourceKey] = anchor.Data.Source,
                            [CompactHashKey] = anchor.Data.Hash,
                            [CompressedCountKey] = anchor.Data.CompressedCount,
                            [CompactAnchorMessageIdKey] = anchor.Message.Id.ToString()
                        }
                    });
                }

                if (IsCompressedFragment(fragments[i], compressedIds))
                    continue;

                rebuilt.Add(fragments[i]);
            }

            fragments.Clear();
            fragments.AddRange(rebuilt);

            env.Persistent.DebugOutput.Write(
                "ApplyCompactNode", "Compact",
                $"Chat {env.Persistent.ChatGuid}: applied compact anchor {anchor.Message.Id}; " +
                $"replaced {compressedIds.Count} message(s) with {anchor.Data.Text.Length} char(s).");

            return Task.FromResult(NodeResult.SuccessResult());
        }

        internal static ScribanRenderResult RenderSummary(
            CompactData data,
            Guid anchorMessageId,
            string template,
            PreNodeExecutionContext executionContext)
        {
            var nodeModel = ScribanPromptRenderer.CreateModel(
                ("summary", data.Text),
                ("source", data.Source ?? string.Empty),
                ("hash", data.Hash ?? string.Empty),
                ("compressed_count", data.CompressedCount),
                ("compressed_through_message_id", data.CompressedThroughMessageId),
                ("created_at_utc", data.CreatedAtUtc.ToString("O")),
                ("anchor_message_id", anchorMessageId.ToString()));
            var model = ScribanExecutionContext.CreatePreModel(executionContext, nodeModel);
            return ScribanPromptRenderer.Render(template, model);
        }

        private static bool IsCompressedFragment(ContextSegment segment, HashSet<Guid> compressedIds)
            => MessageSegmentMetadata.TryGetMessageId(segment.Metadata, out var messageId)
               && compressedIds.Contains(messageId);
    }
}
