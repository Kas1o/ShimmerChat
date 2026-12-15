using System.Text;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Compaction;
using ShimmerChatLib.Generation;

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

        public const string DefaultPromptTemplate =
            "Compress the following conversation into a concise handoff summary. " +
            "Preserve the user's goals, important facts, decisions, constraints, open tasks, " +
            "and exact names, numbers or identifiers needed to continue. " +
            "Output only the summary, in the same language as the conversation.\n\n" +
            ConversationPlaceholder;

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

            if (!PromptTemplate.Contains(ConversationPlaceholder, StringComparison.Ordinal))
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

            var transcript = BuildTranscript(candidate);
            var conversation = previousAnchor == null
                ? transcript
                : $"Previous compact summary:\n{previousAnchor.Data.Text}\n\nNew messages to incorporate:\n{transcript}";
            var prompt = PromptTemplate.Replace(ConversationPlaceholder, conversation, StringComparison.Ordinal);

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
                message = new ChatMessage { Content = summary },
                sender = Sender.System,
                timestamp = DateTime.Now
            };
            CompactMetadata.Write(anchor, data);

            if (env.Persistent.MessageStore is { } store)
            {
                chat.InsertMessage(store, boundary, anchor);
            }
            else
            {
                chat.Messages.Insert(boundary, anchor);
                chat.NormalizeOrder();
                chat.MessageCount = chat.Messages.Count;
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
                    && messages[boundary - 1].CurrentVersion?.toolCalls is { Count: > 0 })
                {
                    boundary--;
                }
            }

            return boundary;
        }

        private static int CountCompactChars(Message message)
        {
            var current = message.CurrentVersion;
            var count = current?.Content?.Length ?? 0;
            if (current?.toolCalls != null)
                count += current.toolCalls.Sum(call => (call.name?.Length ?? 0) + (call.arguments?.Length ?? 0));
            return count;
        }

        private static string BuildTranscript(IEnumerable<Message> messages)
        {
            var builder = new StringBuilder();
            foreach (var message in messages)
            {
                if (message.GenerationState == MessageGenerationState.Regenerating)
                    continue;

                var current = message.CurrentVersion;
                builder.Append('[').Append(message.Order).Append("] ")
                    .Append(RoleLabel(message.sender)).Append(": ")
                    .AppendLine(current?.Content ?? "");

                if (current?.toolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                    {
                        builder.Append("  tool_call ").Append(call.id).Append(' ')
                            .Append(call.name).Append('(').Append(call.arguments).AppendLine(")");
                    }
                }

                if (message.Images is { Count: > 0 } || current?.Images is { Count: > 0 })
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
