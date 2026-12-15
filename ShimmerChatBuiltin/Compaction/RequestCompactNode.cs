using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Compaction;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Compaction
{
    /// <summary>后生成要求 compact 时，临时提示消息使用的角色。</summary>
    public enum CompactRequestRole
    {
        User,
        System,
        Assistant
    }

    /// <summary>
    /// 后生成要求 compact：先追加一条提示消息要求模型输出交接消息并继续下一轮；
    /// 下一轮 assistant 响应到达后，把该响应正文作为 compact 数据写入响应消息的持久化 Metadata。
    /// 响应消息成为新的 compact 锚点，提示消息随后移除。
    /// <para>
    /// 待处理状态保存在提示消息的持久化 Metadata 中（<c>compact_request</c>），
    /// 因此生成中途停止后，下次执行本节点仍能识别并完成捕获。
    /// 注意：本节点每次执行且没有待处理请求时都会发起一次 compact 请求，
    /// 需要自动触发时请配合条件节点，避免每轮对话都追加请求。
    /// </para>
    /// </summary>
    [NodeInfo("node.request_compact", Icon = "🗜", Color = "var(--node-prompt)",
        CategoryKeys = ["category.post"],
        DescriptionKey = "node.request_compact.desc")]
    public class RequestCompactNode : IPostGenerationNode
    {
        public const string DefaultPrompt =
            "Compact our conversation for handoff. Write a self-contained summary that preserves " +
            "the user's goals, important facts, decisions, constraints, open tasks, and exact " +
            "names, numbers or identifiers needed to continue. Output only the handoff message " +
            "in the same language as the conversation.";

        [NodeProperty("prop.request_compact.role", HintKey = "prop.request_compact.role.hint", Order = 10)]
        public CompactRequestRole Role { get; set; } = CompactRequestRole.User;

        [NodeProperty("prop.request_compact.prompt",
            HintKey = "prop.request_compact.prompt.hint", Order = 11, MultiLine = true)]
        public string Prompt { get; set; } = DefaultPrompt;

        [NodeProperty("prop.request_compact.remove_prompt",
            HintKey = "prop.request_compact.remove_prompt.hint", Order = 12)]
        public bool RemovePromptMessage { get; set; } = true;

        public Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            var env = context.Env;
            var loc = env.Persistent.LocService;
            var pending = env.Chat.Messages.LastOrDefault(
                message => message.Metadata.ContainsKey(CompactMetadata.RequestMetadataKey));

            if (pending != null)
                return Task.FromResult(Capture(env, loc, pending));

            if (env.ResponseMessage.toolCalls is { Count: > 0 })
            {
                // 工具调用轮次只负责继续循环；等最后一条纯文本回复再要求 compact
                env.Persistent.DebugOutput.Write(
                    "RequestCompactNode", "CompactRequest",
                    $"Chat {env.Persistent.ChatGuid}: response has tool calls; deferring compact request.");
                return Task.FromResult(PostNodeResult.SuccessResult());
            }

            if (string.IsNullOrWhiteSpace(Prompt))
            {
                return Task.FromResult(PostNodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.compact_request_prompt_empty"]));
            }

            PostChat.Append(
                env,
                new ChatMessage { Content = Prompt },
                ResolveSender(),
                images: null,
                metadata: new Dictionary<string, object>
                {
                    [CompactMetadata.RequestMetadataKey] = true
                });
            env.LoopDirective = PostLoopDirective.Continue;

            env.Persistent.DebugOutput.Write(
                "RequestCompactNode", "CompactRequest",
                $"Chat {env.Persistent.ChatGuid}: appended compact request message and scheduled another round.");

            return Task.FromResult(PostNodeResult.SuccessResult());
        }

        private PostNodeResult Capture(
            PostGenerationEnv env,
            ILocService loc,
            Message pending)
        {
            var current = env.CurrentMessage;
            if (current == null)
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    loc["node_err.compact_request_no_response"],
                    "RequestCompactNode found a pending compact request but CurrentMessage is null.");
            }

            var currentIndex = env.Chat.Messages.IndexOf(current);
            var pendingIndex = env.Chat.Messages.IndexOf(pending);
            if (currentIndex < 0)
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    loc["node_err.compact_request_no_response"],
                    $"CurrentMessage {current.Id} is not in chat {env.Chat.Guid}.");
            }

            if (pendingIndex < 0 || pendingIndex >= currentIndex)
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    loc["node_err.compact_request_not_before_response"],
                    $"Pending request index {pendingIndex}, response index {currentIndex}.");
            }

            if (env.ResponseMessage.toolCalls is { Count: > 0 })
            {
                // 模型选择先调用工具：保留待处理标记，等后续纯文本回复再捕获
                env.Persistent.DebugOutput.Write(
                    "RequestCompactNode", "CompactCaptured",
                    $"Chat {env.Persistent.ChatGuid}: handoff response has tool calls; " +
                    "keeping the pending request for a later plain-text response.");
                return PostNodeResult.SuccessResult();
            }

            var text = env.ResponseText?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(text))
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.ParseError,
                    loc["node_err.compact_request_empty"],
                    $"Assistant response {current.Id} was empty.");
            }

            if (RemovePromptMessage)
            {
                PostChat.Remove(env, pending);
            }
            else
            {
                pending.Metadata.Remove(CompactMetadata.RequestMetadataKey);
                if (env.MessageStore is { } store)
                    env.Chat.SaveMessage(store, pending);
                env.ChatMutated = true;
            }

            var anchorIndex = env.Chat.Messages.IndexOf(current);
            if (anchorIndex < 0)
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    loc["node_err.compact_request_no_response"],
                    $"CurrentMessage {current.Id} disappeared while removing the compact request.");
            }

            var prefix = env.Chat.Messages.Take(anchorIndex).ToList();
            var data = new CompactData
            {
                Text = text,
                Source = CompactSources.PostGenerationRequest,
                Hash = CompactHash.Compute(prefix),
                CompressedCount = prefix.Count,
                CompressedThroughMessageId = prefix.Count > 0 ? prefix[^1].Id.ToString() : null,
                CreatedAtUtc = DateTime.UtcNow
            };
            CompactMetadata.Write(current, data);

            if (env.MessageStore is { } messageStore)
                env.Chat.SaveMessage(messageStore, current);
            env.ChatMutated = true;
            env.LoopDirective = PostLoopDirective.Stop;

            env.Persistent.DebugOutput.Write(
                "RequestCompactNode", "CompactCaptured",
                $"Chat {env.Persistent.ChatGuid}: captured {prefix.Count} compressed message(s) into " +
                $"anchor {current.Id}.");

            return PostNodeResult.SuccessResult();
        }

        private string ResolveSender() => Role switch
        {
            CompactRequestRole.System => Sender.System,
            CompactRequestRole.Assistant => Sender.AI,
            _ => Sender.User
        };
    }
}
