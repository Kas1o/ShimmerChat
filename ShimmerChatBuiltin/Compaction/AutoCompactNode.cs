using System.Text;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Compaction;
using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Compaction
{
    /// <summary>
    /// 前生成自动 compact：未压缩历史超过阈值时，用当前环境中的 API 生成摘要，
    /// 并在压缩边界插入一条持久化的 compact 锚点消息。
    /// <para>
    /// 与其它 Pre 节点不同，本节点会真实写入 Chat 与消息存储：compact 结果必须跨轮次持久化，
    /// 否则下一轮会重新摘要或丢失。锚点之前的所有消息构成被压缩前缀，锚点自身不参与回放。
    /// </para>
    /// </summary>
    [NodeInfo("node.auto_compact", Icon = "🗜", Color = "var(--node-prompt)",
        CategoryKeys = ["category.content", "category.fragment"],
        DescriptionKey = "node.auto_compact.desc")]
    public class AutoCompactNode : IPreGenerationNode
    {
        public const string ConversationPlaceholder = "{conversation}";

        private const string DefaultPromptInstructions =
            "Compress the following conversation into a concise handoff summary. " +
            "Preserve the user's goals, important facts, decisions, constraints, open tasks, " +
            "and exact names, numbers or identifiers needed to continue. " +
            "Output only the summary, in the same language as the conversation.";

        public const string DefaultPromptTemplate =
            DefaultPromptInstructions + "\n\n" + ConversationPlaceholder;

        internal const string DefaultScribanTemplate =
            DefaultPromptInstructions + "\n\n{{ conversation }}";

        [NodeProperty("prop.auto_compact.min_messages", HintKey = "prop.auto_compact.min_messages.hint", Order = 10)]
        public int MinMessages { get; set; } = 20;

        [NodeProperty("prop.auto_compact.min_chars", HintKey = "prop.auto_compact.min_chars.hint", Order = 11)]
        public int MinChars { get; set; } = 8000;

        [NodeProperty("prop.auto_compact.keep_recent", HintKey = "prop.auto_compact.keep_recent.hint", Order = 12)]
        public int KeepRecentMessages { get; set; } = 2;

        [NodeProperty("prop.auto_compact.verify_hash", HintKey = "prop.auto_compact.verify_hash.hint", Order = 13)]
        public bool VerifyHash { get; set; } = true;

        [NodeProperty("prop.auto_compact.prompt_template",
            HintKey = "prop.auto_compact.prompt_template.hint", Order = 14, MultiLine = true)]
        public string PromptTemplate { get; set; } = DefaultPromptTemplate;

        /// <summary>是否用 Scriban 模板生成摘要 Prompt；关闭时保留旧的占位符替换行为。</summary>
        [NodeProperty("prop.auto_compact.use_scriban",
            HintKey = "prop.auto_compact.use_scriban.hint", Order = 15)]
        public bool UseScriban { get; set; }

        /// <summary>
        /// Scriban 模板。可用变量：conversation（旧格式的完整对话文本）、transcript（仅新消息转录）、
        /// messages（sender / role / content / tool_calls / has_tool_calls / images_omitted）、
        /// previous_summary、message_count、candidate_count。
        /// </summary>
        [NodeProperty("prop.auto_compact.template",
            HintKey = "prop.auto_compact.template.hint", Order = 16, MultiLine = true)]
        public string Template { get; set; } = DefaultScribanTemplate;

        public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var env = context.Env;
            var loc = env.Persistent.LocService;

            if (MinMessages < 0 || MinChars < 0 || KeepRecentMessages < 0)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.compact_invalid_parameters"],
                    $"MinMessages={MinMessages}, MinChars={MinChars}, KeepRecentMessages={KeepRecentMessages}.");
            }

            if (!UseScriban && !PromptTemplate.Contains(ConversationPlaceholder, StringComparison.Ordinal))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc.Format("node_err.compact_placeholder_missing", ConversationPlaceholder));
            }

            var chat = env.Persistent.Chat;
            var messages = chat.Messages.ToList();

            if (!CompactHistory.TryFindLatest(messages, out var previousAnchor, out var anchorError))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParseError,
                    loc["node_err.compact_data_invalid"],
                    anchorError);
            }

            if (previousAnchor != null && VerifyHash
                && !CompactHistory.Verify(previousAnchor, messages, out var verifyError))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.CompactHashMismatch,
                    loc["node_err.compact_hash_mismatch"],
                    verifyError);
            }

            var startIndex = previousAnchor?.Index + 1 ?? 0;
            var uncompressedCount = messages.Count - startIndex;
            var keepCount = Math.Min(KeepRecentMessages, uncompressedCount);
            var candidateCount = uncompressedCount - keepCount;
            if (candidateCount <= 0)
                return NodeResult.SuccessResult();

            var boundary = AdjustBoundary(messages, startIndex, startIndex + candidateCount);
            if (boundary <= startIndex)
                return NodeResult.SuccessResult();

            var candidate = messages.GetRange(startIndex, boundary - startIndex);
            var candidateChars = candidate.Sum(CountCompactChars);
            if (candidate.Count < MinMessages && candidateChars < MinChars)
                return NodeResult.SuccessResult();

            var api = env.Transient.API;
            if (api == null)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ApiUnavailable,
                    loc["node_err.compact_no_api"],
                    "AutoCompactNode requires TransientEnv.API; place API Select before this node.");
            }

            string prompt;
            if (UseScriban)
            {
                var rendered = RenderPrompt(candidate, previousAnchor?.Data.Text, Template, context);
                if (!rendered.Success)
                {
                    return NodeResult.Failure(
                        NodeErrorCodes.TemplateRenderError,
                        loc.Format("node_err.template_render_failed", rendered.ErrorText),
                        rendered.Details);
                }

                prompt = rendered.Text ?? string.Empty;
            }
            else
            {
                var transcript = BuildTranscript(candidate);
                var conversation = previousAnchor == null
                    ? transcript
                    : $"Previous compact summary:\n{previousAnchor.Data.Text}\n\nNew messages to incorporate:\n{transcript}";
                prompt = PromptTemplate.Replace(ConversationPlaceholder, conversation, StringComparison.Ordinal);
            }

            string summary;
            try
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var builder = new PromptBuilder
                {
                    Messages = [(new ChatMessage { Content = prompt }, PromptBuilder.From.user)]
                };
                var response = await api.ChatClient.GenerateAsync(builder);
                context.CancellationToken.ThrowIfCancellationRequested();
                summary = response.Body.Content?.Trim() ?? "";
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ServiceError,
                    loc.Format("node_err.compact_generate_failed", ex.Message),
                    ex.ToString());
            }

            if (string.IsNullOrWhiteSpace(summary))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParseError,
                    loc["node_err.compact_empty_summary"],
                    $"Model returned an empty summary for {candidate.Count} candidate message(s).");
            }

            var prefix = messages.GetRange(0, boundary);
            var data = new CompactData
            {
                Text = summary,
                Source = CompactSources.PreGenerationAuto,
                Hash = CompactHash.Compute(prefix),
                CompressedCount = prefix.Count,
                CompressedThroughMessageId = prefix.Count > 0 ? prefix[^1].Id.ToString() : null,
                CreatedAtUtc = DateTime.UtcNow
            };

            var anchor = new Message
            {
                sender = Sender.System,
                timestamp = DateTime.Now
            };
            anchor.ApplyChatMessage(new ChatMessage { Content = summary });
            CompactMetadata.Write(anchor, data);

            if (env.Persistent.MessageStore is { } store)
            {
                chat.InsertMessage(store, boundary, anchor);
                chat.Save(env.Persistent.KVData);
            }
            else
            {
                chat.InsertMessageAtActiveIndex(boundary, anchor);
            }

            env.Persistent.DebugOutput.Write(
                "AutoCompactNode", "Compact",
                $"Chat {env.Persistent.ChatGuid}: compacted {prefix.Count} message(s) into anchor {anchor.Id} " +
                $"at index {boundary}; kept {chat.Messages.Count - boundary - 1} message(s) after the anchor.");

            return NodeResult.SuccessResult();
        }

        /// <summary>
        /// 调整压缩边界，避免把 assistant(tool_calls) 与其后的 tool_result 拆开。
        /// 返回 &lt;= startIndex 表示当前轮不适合压缩（例如整个不完整工具调用段都必须保留）。
        /// </summary>
        private static int AdjustBoundary(IReadOnlyList<Message> messages, int startIndex, int boundary)
        {
            while (boundary > startIndex && boundary < messages.Count
                   && string.Equals(messages[boundary].sender, Sender.ToolResult, StringComparison.OrdinalIgnoreCase))
            {
                boundary--;
                while (boundary > startIndex
                       && string.Equals(messages[boundary - 1].sender, Sender.ToolResult, StringComparison.OrdinalIgnoreCase))
                {
                    boundary--;
                }

                if (boundary > startIndex
                    && string.Equals(messages[boundary - 1].sender, Sender.AI, StringComparison.OrdinalIgnoreCase)
                    && messages[boundary - 1].ToolCalls is { Count: > 0 })
                {
                    boundary--;
                }
            }

            return boundary;
        }

        private static int CountCompactChars(Message message)
        {
            var count = message.Content?.Length ?? 0;
            if (message.ToolCalls != null)
                count += message.ToolCalls.Sum(call => (call.name?.Length ?? 0) + (call.arguments?.Length ?? 0));
            return count;
        }

        /// <summary>构造自动压缩模板模型；messages 跳过正在重新生成的占位消息，与旧转录一致。</summary>
        internal static ScribanRenderResult RenderPrompt(
            IReadOnlyList<Message> candidate,
            string? previousSummary,
            string template,
            PreNodeExecutionContext executionContext)
        {
            var transcript = BuildTranscript(candidate);
            var conversation = previousSummary == null
                ? transcript
                : $"Previous compact summary:\n{previousSummary}\n\nNew messages to incorporate:\n{transcript}";

            var messages = new List<object?>();
            foreach (var message in candidate)
            {
                if (message.GenerationState == MessageGenerationState.Regenerating)
                    continue;

                var calls = ScribanPromptRenderer.CreateArray(
                    (message.ToolCalls ?? []).Select(call =>
                        (object?)ScribanPromptRenderer.CreateObject(
                            ("id", call.id ?? string.Empty),
                            ("name", call.name ?? string.Empty),
                            ("arguments", call.arguments ?? string.Empty))));
                messages.Add(ScribanPromptRenderer.CreateObject(
                    ("sender", message.sender),
                    ("role", RoleLabel(message.sender)),
                    ("content", message.Content ?? string.Empty),
                    ("tool_calls", calls),
                    ("has_tool_calls", message.ToolCalls is { Count: > 0 }),
                    ("images_omitted", message.Images is { Count: > 0 })));
            }

            var nodeModel = ScribanPromptRenderer.CreateModel(
                ("conversation", conversation),
                ("transcript", transcript),
                ("previous_summary", previousSummary),
                ("messages", ScribanPromptRenderer.CreateArray(messages)),
                ("message_count", messages.Count),
                ("candidate_count", candidate.Count));
            var model = ScribanExecutionContext.CreatePreModel(executionContext, nodeModel);
            return ScribanPromptRenderer.Render(template, model);
        }

        private static string BuildTranscript(IEnumerable<Message> messages)
        {
            var builder = new StringBuilder();
            foreach (var message in messages)
            {
                if (message.GenerationState == MessageGenerationState.Regenerating)
                    continue;

                builder.Append(RoleLabel(message.sender)).Append(": ")
                    .AppendLine(message.Content ?? "");

                if (message.ToolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                    {
                        builder.Append("  tool_call ").Append(call.id).Append(' ')
                            .Append(call.name).Append('(').Append(call.arguments).AppendLine(")");
                    }
                }

                if (message.Images is { Count: > 0 })
                    builder.AppendLine("  [images omitted]");
            }

            return builder.ToString();
        }

        private static string RoleLabel(string sender) => sender.ToLowerInvariant() switch
        {
            Sender.User => "User",
            Sender.AI => "Assistant",
            Sender.System => "System",
            Sender.ToolResult => "Tool Result",
            _ => sender
        };
    }
}
