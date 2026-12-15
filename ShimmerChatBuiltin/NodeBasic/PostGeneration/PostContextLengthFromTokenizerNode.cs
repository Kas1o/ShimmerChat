using SharperLLM.Util;
using ShimmerChatBuiltin.Tokenization;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.NodeBasic.PostGeneration
{
    /// <summary>
    /// 用本地配置的 Tokenizer 估算本轮总上下文长度：前生成片段文本 + 本轮响应文本。
    /// 适用于 provider 不返回 usage 的场景；token 数量是估算值，不含角色标记、工具定义等协议开销。
    /// </summary>
    [NodeInfo("node.post_context_length_tokenizer",
        Icon = "🔢",
        Color = "var(--node-config)",
        CategoryKeys = ["category.post", "category.variable"],
        DescriptionKey = "node.post_context_length_tokenizer.desc")]
    public class PostContextLengthFromTokenizerNode : IPostGenerationNode
    {
        [NodeProperty("prop.post_context_length_tokenizer.ss_key",
            HintKey = "prop.post_context_length_tokenizer.ss_key.hint", Order = 10)]
        public string SharedStateKey { get; set; } = "";

        public Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var env = context.Env;
            var loc = env.Persistent.LocService;

            if (string.IsNullOrWhiteSpace(SharedStateKey))
            {
                return Task.FromResult(PostNodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.context_length_ss_key_empty"]));
            }

            var load = TokenizerAccess.Load(env.Persistent.KVData);
            if (!load.Success)
            {
                return Task.FromResult(load.Failure switch
                {
                    TokenizerLoadFailure.MissingConfig => PostNodeResult.Failure(
                        NodeErrorCodes.ConfigNotFound,
                        loc["node_err.context_length_tokenizer_not_configured"],
                        load.Detail),
                    TokenizerLoadFailure.FileNotFound => PostNodeResult.Failure(
                        NodeErrorCodes.ConfigNotFound,
                        loc.Format("node_err.context_length_tokenizer_file_missing", load.ResolvedPath ?? ""),
                        load.Detail),
                    _ => PostNodeResult.Failure(
                        NodeErrorCodes.ServiceError,
                        loc.Format("node_err.context_length_tokenizer_load_failed", load.Detail ?? ""),
                        load.Detail)
                });
            }

            var tokenizer = load.Tokenizer!;
            try
            {
                var total = 0;
                foreach (var fragment in env.PreFragments)
                    total += CountMessage(tokenizer, fragment.Message, includeContent: true);

                total += TokenizerAccess.CountTokens(tokenizer, env.ResponseText);
                total += CountMessage(tokenizer, env.ResponseMessage, includeContent: false);

                env.SharedState[SharedStateKey] = total;
            }
            catch (Exception ex)
            {
                return Task.FromResult(PostNodeResult.Failure(
                    NodeErrorCodes.ServiceError,
                    loc.Format("node_err.context_length_tokenizer_encode_failed", ex.Message),
                    ex.ToString()));
            }

            return Task.FromResult(PostNodeResult.SuccessResult());
        }

        private static int CountMessage(
            Tokenizers.HuggingFace.Tokenizer.Tokenizer tokenizer,
            ChatMessage? message,
            bool includeContent)
        {
            if (message == null)
                return 0;

            var total = includeContent ? TokenizerAccess.CountTokens(tokenizer, message.Content) : 0;
            total += TokenizerAccess.CountTokens(tokenizer, message.thinking);

            if (message.toolCalls != null)
            {
                foreach (var call in message.toolCalls)
                {
                    total += TokenizerAccess.CountTokens(tokenizer, call.name);
                    total += TokenizerAccess.CountTokens(tokenizer, call.arguments);
                }
            }

            return total;
        }
    }
}
