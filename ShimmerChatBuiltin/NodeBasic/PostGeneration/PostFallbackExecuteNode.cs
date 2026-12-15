using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.NodeBasic.PostGeneration
{
    /// <summary>
    /// 后处理回退执行：按顺序执行回退列表，遇到第一个成功结果即停止。
    /// 与 Pre 管线的 <see cref="PreGeneration.FallbackExecuteNode"/> 语义一致：
    /// 失败分支的副作用不会回滚，调用方需要自行保证分支可重试或只写幂等状态。
    /// </summary>
    [NodeInfo("node.post_fallback_execute",
        Icon = "↩",
        Color = "var(--node-flow)",
        CategoryKeys = ["category.post", "category.flow"],
        DescriptionKey = "node.post_fallback_execute.desc")]
    public class PostFallbackExecuteNode : IPostGenerationNode
    {
        [NodeProperty("prop.post_fallback_execute.fallback_list",
            HintKey = "prop.post_fallback_execute.fallback_list.hint", Order = 10)]
        public List<PostGenerationNodeWrapper>? FallbackList { get; set; } = new();

        public async Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;
            if (FallbackList == null || FallbackList.Count == 0)
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.post_fallback_empty"]);
            }

            var failures = new List<PostNodeResult>();
            foreach (var node in FallbackList)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var result = await node.ExecuteAsync(context);
                if (result.Success)
                    return result;

                failures.Add(result);
                context.Env.Persistent.DebugOutput.Write(
                    "PostFallbackExecuteNode", "Fallback",
                    $"Fallback branch failed: [{result.Code ?? NodeErrorCodes.CommonError}] " +
                    $"{result.NodeName ?? "?"}: {result.Message}");
            }

            var details = string.Join("\n", failures.Select(result =>
                $"[{result.Code ?? NodeErrorCodes.CommonError}] " +
                $"{result.NodeName ?? "?"}: {result.Message}"));
            return PostNodeResult.Failure(
                NodeErrorCodes.CommonError,
                loc["node_err.post_fallback_all_failed"],
                details);
        }
    }
}
