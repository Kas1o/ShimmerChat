using System.Globalization;
using Newtonsoft.Json.Linq;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.NodeBasic.PostGeneration
{
    public enum GenerationMetadataSource
    {
        /// <summary>OpenAI Chat Completion 响应中的 <c>usage.total_tokens</c>。</summary>
        OpenAIChatCompletionUsage
    }

    /// <summary>
    /// 从本轮响应的生成元信息中读取总上下文长度，写入 SharedState。
    /// 当前实现只支持 OpenAI Chat Completion 的 <c>usage.total_tokens</c>；
    /// provider 没有返回该字段时显式失败，由后处理回退节点决定是否改用 Tokenizer 计算。
    /// </summary>
    [NodeInfo("node.post_context_length_usage",
        Icon = "🔢",
        Color = "var(--node-config)",
        CategoryKeys = ["category.post", "category.variable"],
        DescriptionKey = "node.post_context_length_usage.desc")]
    public class PostContextLengthFromUsageNode : IPostGenerationNode
    {
        [NodeProperty("prop.post_context_length_usage.source",
            HintKey = "prop.post_context_length_usage.source.hint", Order = 10)]
        public GenerationMetadataSource Source { get; set; } =
            GenerationMetadataSource.OpenAIChatCompletionUsage;

        [NodeProperty("prop.post_context_length_usage.ss_key",
            HintKey = "prop.post_context_length_usage.ss_key.hint", Order = 20)]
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

            if (Source != GenerationMetadataSource.OpenAIChatCompletionUsage)
            {
                return Task.FromResult(PostNodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc.Format("node_err.context_length_unknown_source", Source)));
            }

            if (!TryReadTotalTokens(
                    env.ResponseMessage.GenerationMetadata,
                    out var totalTokens,
                    out var failure,
                    out var error))
            {
                return Task.FromResult(PostNodeResult.Failure(
                    failure == UsageReadFailure.Missing
                        ? NodeErrorCodes.DataMissing
                        : NodeErrorCodes.ParseError,
                    loc["node_err.context_length_usage_missing"],
                    error));
            }

            env.SharedState[SharedStateKey] = totalTokens;
            return Task.FromResult(PostNodeResult.SuccessResult());
        }

        private enum UsageReadFailure
        {
            Missing,
            Invalid
        }

        private static bool TryReadTotalTokens(
            Dictionary<string, object>? metadata,
            out int totalTokens,
            out UsageReadFailure failure,
            out string? error)
        {
            totalTokens = 0;
            failure = UsageReadFailure.Missing;
            error = null;

            if (metadata == null || !metadata.TryGetValue("usage", out var rawUsage) || rawUsage == null)
            {
                error = "ResponseMessage.GenerationMetadata does not contain a non-null 'usage' field.";
                return false;
            }

            JToken usageToken;
            try
            {
                usageToken = rawUsage as JToken ?? JToken.FromObject(rawUsage);
            }
            catch (Exception ex)
            {
                failure = UsageReadFailure.Invalid;
                error = $"GenerationMetadata['usage'] cannot be converted to JSON: {ex.Message}";
                return false;
            }

            if (usageToken is not JObject usage)
            {
                failure = UsageReadFailure.Invalid;
                error = $"GenerationMetadata['usage'] is not a JSON object (got {usageToken.Type}).";
                return false;
            }

            var totalToken = usage["total_tokens"];
            if (totalToken == null || totalToken.Type == JTokenType.Null)
            {
                error = "GenerationMetadata['usage'] does not contain 'total_tokens'.";
                return false;
            }

            long value;
            if (totalToken.Type == JTokenType.Integer)
            {
                value = totalToken.Value<long>();
            }
            else if (totalToken.Type == JTokenType.String
                && long.TryParse(totalToken.Value<string>(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
            }
            else
            {
                failure = UsageReadFailure.Invalid;
                error = $"GenerationMetadata['usage']['total_tokens'] is not an integer (got {totalToken.Type}).";
                return false;
            }

            if (value < 0 || value > int.MaxValue)
            {
                failure = UsageReadFailure.Invalid;
                error = $"GenerationMetadata['usage']['total_tokens'] is out of range: {value}.";
                return false;
            }

            totalTokens = (int)value;
            return true;
        }
    }
}
