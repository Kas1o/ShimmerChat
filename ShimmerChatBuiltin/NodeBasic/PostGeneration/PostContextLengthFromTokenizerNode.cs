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
        /// <summary>
        /// 指定使用的 Tokenizer 配置；留空表示跟随 Tokenizer 配置面板中当前使用的配置。
        /// 值来自「Tokenizer 配置」面板中的配置 Id。
        /// </summary>
        [NodeProperty("prop.tokenizer_profile",
            HintKey = "prop.tokenizer_profile.hint", Order = 0,
            OptionsKey = "tokenizer_profiles", OptionsSearchable = true, ShowOptionDescription = true,
            OptionsDefaultLabelKey = "prop.tokenizer_profile.default")]
        public string TokenizerProfileId { get; set; } = string.Empty;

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

            var load = TokenizerAccess.Load(env.Persistent.KVData, TokenizerProfileId);
            if (!load.Success)
            {
                var (code, message) = TokenizerAccess.DescribeFailure(load, loc);
                return Task.FromResult(PostNodeResult.Failure(code, message, load.Detail));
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
