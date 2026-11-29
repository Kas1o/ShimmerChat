using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Memory
{
    /// <summary>
    /// 记忆工具：新增 / 删除 / 搜索。文本写入真值库，向量写穿到当前模型索引。
    /// <para>
    /// 实现 <see cref="IToolV3"/>：本轮取消令牌贯穿嵌入、向量写入与检索；
    /// 未配置嵌入模型 / 宿主没有向量存储 / 索引未就绪都返回结构化失败，而不是抛异常。
    /// </para>
    /// </summary>
    public class MemoryToolV2 : IAutoCreateToolV2, IToolV3
    {
        private readonly PersistentEnv _env;

        public static string NameKey => "tool.memory";
        public static string DescriptionKey => "tool.memory.desc";
        public static string[] CategoryKeys => ["category.memory"];

        public MemoryToolV2()
        {
            _env = null!;
        }

        private MemoryToolV2(PersistentEnv env)
        {
            _env = env;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) => new MemoryToolV2(env);

        public Tool GetDefinition() => new()
        {
            name = "MemoryTool",
            description = "A tool for managing memory in conversations. Supports add, delete, and search with similarity or keyword mode.",
            parameters =
            [
                (new ToolParameter { name = "action", type = ParameterType.String, description = "Action: add, delete, or search.", @enum = ["add", "delete", "search"] }, true),
                (new ToolParameter { name = "content", type = ParameterType.String, description = "Content to add or search for." }, false),
                (new ToolParameter { name = "id", type = ParameterType.String, description = "The ID of the memory to delete." }, false),
                (new ToolParameter { name = "search_mode", type = ParameterType.String, description = "Search mode: similarity or keyword.", @enum = ["similarity", "keyword"] }, false)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (_env is null)
                throw new InvalidOperationException("MemoryToolV2 必须通过 Create(PersistentEnv) 创建。");

            if (!context.TryGetArguments<InputAction>(out var action, out var argumentError) ||
                action == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            var vectorStore = _env.VectorStore;
            if (vectorStore == null)
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    "The memory vector store is not available in this host.");

            var (config, configError) = MemoryModelConfig.Load(_env.KVData);
            if (config is null)
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    "Embedding model is not configured. Configure it in Settings → Memory.",
                    configError);

            var agentId = MemoryPartition.ForAgent(_env.AgentGuid);
            var service = new MemoryIndexService(MemoryStoreProvider.Current, vectorStore, config);

            return action.action?.ToLowerInvariant() switch
            {
                "add" => await HandleAdd(service, agentId, action, ct),
                "delete" => await HandleDelete(service, agentId, action, ct),
                "search" => await HandleSearch(service, agentId, action, ct),
                null or "" => ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'action' is required."),
                _ => ToolResult.Fail(ToolErrorCodes.InvalidArguments, $"Unknown action '{action.action}'.")
            };
        }

        private async Task<ToolResult> HandleAdd(
            MemoryIndexService service, string agentId, InputAction action, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(action.content))
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments, "'content' cannot be empty when adding memory.");

            try
            {
                var record = await service.AddAsync(
                    agentId, action.content, source: _env.ChatGuid.ToString(), ct: ct);
                return ToolResult.Ok($"Memory added: {record.Id}");
            }
            catch (MemoryVectorSyncException ex)
            {
                return ToolResult.Fail(ToolErrorCodes.ServiceError, ex.Message, ex.ToString());
            }
        }

        private async Task<ToolResult> HandleDelete(
            MemoryIndexService service, string agentId, InputAction action, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(action.id))
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments, "'id' cannot be empty when deleting memory.");

            var record = MemoryStoreProvider.Current.Get(action.id);
            // 不存在 / 不属于当前 Agent：作为查询结果告诉模型，不是工具故障。
            if (record is null || !string.Equals(record.AgentId, agentId, StringComparison.Ordinal))
                return ToolResult.Ok($"Memory with ID {action.id} not found.");

            await service.DeleteAsync(action.id, ct);
            return ToolResult.Ok($"Memory with ID {action.id} deleted.");
        }

        private async Task<ToolResult> HandleSearch(
            MemoryIndexService service, string agentId, InputAction action, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(action.content))
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments, "'content' cannot be empty when searching memory.");

            if (string.Equals(action.search_mode, "keyword", StringComparison.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();

                var keywordHits = service.SearchKeyword(agentId, action.content, 5);
                if (keywordHits.Count == 0) return ToolResult.Ok("Search Results: (empty)");

                return ToolResult.Ok("Search Results:\n" +
                    string.Join("\n", keywordHits.Select(x => $"ID: {x.Id}, Content: {x.Content}")));
            }

            try
            {
                var hits = await service.SearchAsync(agentId, [action.content], 5, 0f, ct);
                if (hits.Count == 0) return ToolResult.Ok("Search Results: (empty)");

                return ToolResult.Ok("Search Results:\n" + string.Join("\n",
                    hits.Select(x => $"ID: {x.Id}, Score: {x.Score:F4}, Content: {x.Content}")));
            }
            catch (MemoryNotReadyException ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    $"Memory index is not ready ({ex.Status}). Build or verify it in Settings first.",
                    ex.ToString());
            }
        }

        private sealed class InputAction
        {
            public string? action { get; set; }
            public string? content { get; set; }
            public string? id { get; set; }
            public string? search_mode { get; set; }
        }
    }
}
