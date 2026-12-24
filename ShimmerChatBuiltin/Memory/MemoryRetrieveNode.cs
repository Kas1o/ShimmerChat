using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Memory
{
    /// <summary>
    /// 记忆检索注入节点：用最近的对话消息作为查询，从当前模型的记忆索引里召回相关条目。
    /// 索引未就绪时明确失败，不静默返回空结果。
    /// </summary>
    [NodeInfo("node.memory_retrieve", Icon = "🔍", Color = "var(--node-memory)", CategoryKeys = ["category.content", "category.memory_node"])]
    public class MemoryRetrieveNode : IPreGenerationNode
    {
        internal const string DefaultScribanTemplate =
            "System Auto Recall Memories:\n{\n{{ memory_text }}\n}";

        /// <summary>指定使用的嵌入配置；留空表示使用当前激活配置。</summary>
        [NodeProperty("prop.memory_retrieve.profile", HintKey = "prop.memory_retrieve.profile.hint", Order = -1,
            OptionsKey = "embedding_profiles", OptionsSearchable = true)]
        public string EmbeddingProfileId { get; set; } = string.Empty;

        /// <summary>用于检索的最近消息数量</summary>
        [NodeProperty("prop.memory_retrieve.recent_messages", HintKey = "prop.memory_retrieve.recent_messages.hint")]
        public int RecentMessageCount { get; set; } = 3;

        /// <summary>相似度阈值 (0.0 ~ 1.0)</summary>
        [NodeProperty("prop.memory_retrieve.similarity_threshold", HintKey = "prop.memory_retrieve.similarity_threshold.hint")]
        public float SimilarityThreshold { get; set; } = 0.5f;

        /// <summary>注入位置（-1 为开头，-2 为末尾）</summary>
        [NodeProperty("prop.memory_retrieve.insert_position", HintKey = "prop.memory_retrieve.insert_position.hint")]
        public int InsertPosition { get; set; } = 0;

        /// <summary>每条查询召回条数</summary>
        [NodeProperty("prop.memory_retrieve.top_k", HintKey = "prop.memory_retrieve.top_k.hint")]
        public int TopK { get; set; } = 3;

        /// <summary>是否用 Scriban 模板生成召回块；关闭时保留旧的固定包装。</summary>
        [NodeProperty("prop.memory_retrieve.use_scriban", HintKey = "prop.memory_retrieve.use_scriban.hint")]
        public bool UseScriban { get; set; }

        /// <summary>
        /// Scriban 模板。可用变量：memories（去重后的 id / content / score / tags / updated_at）、
        /// memory_text、memory_count（原始命中数）、profile。
        /// </summary>
        [NodeProperty("prop.memory_retrieve.template", HintKey = "prop.memory_retrieve.template.hint", MultiLine = true)]
        public string Template { get; set; } = DefaultScribanTemplate;

        public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;
            var kvData = context.Env.Persistent.KVData;
            var agentGuid = context.Env.Persistent.AgentGuid;
            var chat = context.Env.Persistent.Chat;
            var vectorStore = context.Env.Persistent.VectorStore;

            if (vectorStore is null)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ServiceError,
                    loc["node_err.memory_no_vector_store"]);
            }

            var (config, configError) = MemoryModelConfig.Load(kvData, EmbeddingProfileId);
            if (config is null)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    configError ?? loc["node_err.memory_no_model"]);
            }

            var recentMessages = context.Env.Transient.Fragments
                .Where(f => f.From != PromptBuilder.From.tool_result && !string.IsNullOrEmpty(f.Message.Content))
                .Reverse()
                .Take(Math.Max(1, RecentMessageCount))
                .Reverse()
                .ToList();

            if (recentMessages.Count == 0)
                return NodeResult.SuccessResult();

            var service = new MemoryIndexService(MemoryStoreProvider.Current, vectorStore, config);

            try
            {
                var hits = await service.SearchAsync(
                    MemoryPartition.ForAgent(agentGuid),
                    recentMessages.Select(x => x.Message.Content!).ToList(),
                    Math.Max(1, TopK),
                    SimilarityThreshold,
                    context.CancellationToken);

                MemoryRecallLog.Save(kvData, chat.Guid, new MemoryRecallSnapshot
                {
                    At = DateTimeOffset.UtcNow,
                    Status = "ok",
                    Model = config.ModelName,
                    Hits = hits.Take(10)
                        .Select(x => new MemoryRecallEntry(x.Id, x.Score, x.Content))
                        .ToList()
                });

                if (hits.Count == 0)
                    return NodeResult.SuccessResult();

                string memoryContent;
                if (UseScriban)
                {
                    var renderedMemory = RenderMemories(hits, config.DisplayName, Template, context);
                    if (!renderedMemory.Success)
                    {
                        return NodeResult.Failure(
                            NodeErrorCodes.TemplateRenderError,
                            loc.Format("node_err.template_render_failed", renderedMemory.ErrorText),
                            renderedMemory.Details);
                    }

                    memoryContent = renderedMemory.Text ?? string.Empty;
                }
                else
                {
                    var memoryText = string.Join("\n---\n", hits.Select(x => x.Content).Distinct());
                    memoryContent = $"System Auto Recall Memories:\n{{\n{memoryText}\n}}";
                }

                var segment = new ContextSegment
                {
                    SourceType = typeof(MemoryRetrieveNode),
                    Message = new ChatMessage { Content = memoryContent },
                    From = PromptBuilder.From.system,
                    Metadata = new Dictionary<string, object>
                    {
                        ["memoryCount"] = hits.Count,
                        ["memoryProfile"] = config.DisplayName
                    }
                };

                if (InsertPosition < 0 || InsertPosition >= context.Env.Transient.Fragments.Count)
                    context.Env.Transient.Fragments.Add(segment);
                else
                    context.Env.Transient.Fragments.Insert(InsertPosition, segment);

                return NodeResult.SuccessResult();
            }
            catch (MemoryNotReadyException ex)
            {
                MemoryRecallLog.Save(kvData, chat.Guid, new MemoryRecallSnapshot
                {
                    At = DateTimeOffset.UtcNow,
                    Status = ex.Status.ToString(),
                    Model = config.ModelName
                });

                return NodeResult.Failure(
                    NodeErrorCodes.DataMissing,
                    loc.Format("node_err.memory_not_ready", ex.Status),
                    details: ex.Message);
            }
            catch (Exception ex)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ServiceError,
                    loc["node_err.memory_retrieve_failed"],
                    details: ex.ToString());
            }
        }

        /// <summary>用去重后的命中构造模板模型；保留原始 memory_count 供说明与兼容。</summary>
        internal static ScribanRenderResult RenderMemories(
            IReadOnlyList<MemoryHit> hits,
            string profileName,
            string template,
            PreNodeExecutionContext? executionContext = null)
        {
            var distinctHits = hits
                .GroupBy(hit => hit.Content, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            var memoryText = string.Join("\n---\n", distinctHits.Select(hit => hit.Content));
            var memories = ScribanPromptRenderer.CreateArray(distinctHits.Select(hit =>
                (object?)ScribanPromptRenderer.CreateObject(
                    ("id", hit.Id),
                    ("content", hit.Content),
                    ("score", hit.Score),
                    ("tags", hit.Tags),
                    ("updated_at", hit.UpdatedAt.ToString("O")))));
            var nodeModel = ScribanPromptRenderer.CreateModel(
                ("memories", memories),
                ("memory_text", memoryText),
                ("memory_count", hits.Count),
                ("profile", profileName));
            var model = executionContext is null
                ? nodeModel
                : ScribanExecutionContext.CreatePreModel(executionContext, nodeModel);
            return ScribanPromptRenderer.Render(template, model);
        }
    }
}
