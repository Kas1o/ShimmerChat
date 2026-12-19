using System.Collections.ObjectModel;
using Newtonsoft.Json;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.SubAgent
{
    [NodeInfo("node.post_sub_agent", Icon = "🤖", Color = "var(--node-subagent)", CategoryKeys = ["category.flow", "category.sub_agent", "category.post"])]
    public class PostSubAgentNode : IPostGenerationNode
    {

        [NodeProperty("editor_subagent.label", HintKey = "editor_subagent.select_hint", Order = -1,
            OptionsKey = "subagent_configs", ShowOptionDescription = true,
            OptionsDefaultLabelKey = "editor_subagent.disabled_option")]
        public string ConfigGuid { get; set; } = "";

        [NodeProperty("prop.post_sub_agent.output_mode", HintKey = "prop.post_sub_agent.output_mode.hint",
            OptionsKey = "subagent_output_modes", ShowOptionDescription = true,
            OptionsDefaultLabelKey = "editor_subagent.inherit_option")]
        public string OutputMode { get; set; } = "";

        [NodeProperty("prop.post_sub_agent.max_iterations", HintKey = "prop.post_sub_agent.max_iterations.hint")]
        public int MaxIterations { get; set; } = Int32.MaxValue;

        [NodeProperty("prop.post_sub_agent.include_full_context", HintKey = "prop.post_sub_agent.include_full_context.hint")]
        public bool IncludeFullContext { get; set; } = false;

		[NodeProperty("prop.post_sub_agent.ai_output_as", HintKey = "prop.post_sub_agent.ai_output_as.hint")]
		public PromptBuilder.From AIOutputAs { get; set; } = PromptBuilder.From.assistant;

		[NodeProperty("prop.post_sub_agent.shared_guid", HintKey = "prop.post_sub_agent.shared_guid.hint")]
        public bool SharedGuid { get; set; } = false;

        public async Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;

            if (string.IsNullOrWhiteSpace(ConfigGuid))
                return PostNodeResult.SuccessResult();

            var kvData = context.Env.Persistent.KVData;
            var config = LoadConfig(kvData, ConfigGuid);
            if (config == null)
                return Fail(NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.subagent_config_not_found", ConfigGuid));

            var rootNode = ResolveTree(config, kvData, context.Env.Persistent.Serializer);
            if (rootNode == null)
                return Fail(NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.subagent_no_tree", config.Name));

            if (config.InteractionPolicy == CapabilityPolicy.Consume)
            {
                return Fail(NodeErrorCodes.CapabilityPolicyUnsupported,
                    loc.Format("node_err.subagent_consume_requires_tool_call", config.Name));
            }

            var agentGuid = SharedGuid ? context.Env.Persistent.AgentGuid : config.Guid;
            GenerationContext childContext;
            try
            {
                childContext = GenerationContextFactory.DeriveForSubAgent(
                    context.Env.Persistent.Context,
                    new GenerationEnvironmentDescriptor(
                        GenerationOrigin.PostSubAgent, context.Env.Persistent.ChatGuid, agentGuid,
                        SourceId: config.Guid.ToString(), DisplayName: config.Name),
                    config.InteractionPolicy,
                    config.Name);
            }
            catch (CapabilityUnavailableException ex)
            {
                return Fail(NodeErrorCodes.ToolCapabilityUnavailable,
                    loc.Format("node_err.subagent_capability_unavailable", config.Name, ex.Message));
            }

            // 1. 创建隔离的 PreGenerationEnv，构建聊天历史
            // MessageStore 故意留空：虚拟 Chat 复用了父会话的 Guid，
            // 后处理节点若在此落库会把子代理的消息写进父会话存储。
            var persistent = new PersistentEnv
            {
                KVData = kvData,
                ToolRegistry = context.Env.Persistent.ToolRegistry,
                Serializer = context.Env.Persistent.Serializer,
                LocService = context.Env.Persistent.LocService,
                DebugOutput = context.Env.Persistent.DebugOutput,
                PostGenerationManager = context.Env.Persistent.PostGenerationManager,
                Chat = new Chat { Name = "sub", Guid = context.Env.Persistent.ChatGuid },
                Agent = CreateVirtualAgent(config, agentGuid),
                Services = context.Env.Persistent.Services,
                Context = childContext
            };

            var subEnv = new PreGenerationEnv(persistent);

            var chatMessages = new List<Message>();

            if (IncludeFullContext)
            {
                // 传入完整上下文：将 PreFragments 映射为 Message 列表
                foreach (var seg in context.Env.PreFragments)
                {
                    var node = new Message
                    {
                        sender = FragmentFromToSender(seg.From),
                        timestamp = DateTime.Now
                    };
                    node.ApplyChatMessage(seg.Message, replaceImages: true);
                    chatMessages.Add(node);
                }
            }

            // 始终将当前 ResponseText 作为末尾用户消息追加
            var responseNode = new Message
            {
                sender = AIOutputAs switch
                {
                    PromptBuilder.From.system => Sender.System,
                    PromptBuilder.From.assistant => Sender.AI,
                    PromptBuilder.From.user => Sender.User,
                    PromptBuilder.From.tool_result => Sender.ToolResult,
                    var x => x.ToString()
                },
                timestamp = DateTime.Now
            };
            responseNode.ApplyChatMessage(new ChatMessage { Content = context.Env.ResponseText });
            chatMessages.Add(responseNode);

            persistent.Chat.SetLinearMessages(chatMessages);

            // 2. 执行 SubAgent 修饰器树
            try
            {
                var ctx = new PreNodeExecutionContext(subEnv, context.CancellationToken);
                var result = await rootNode.ExecuteAsync(ctx);
                if (!result.Success)
                    return Fail(NodeErrorCodes.ServiceError,
                        loc.Format("node_err.subagent_tree_failed", result.Message));
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                // 用户取消：不要伪装成"子代理树失败"，由宿主按取消收尾。
                throw;
            }
            catch (Exception ex)
            {
                return Fail(NodeErrorCodes.ServiceError,
                    loc.Format("node_err.subagent_tree_failed", ex.Message));
            }

            // 3. API：由修饰器树中的 APISelectNode 设置
            if (subEnv.Transient.API == null)
                return Fail(NodeErrorCodes.ApiUnavailable, loc["node_err.subagent_no_api"]);

            // 4. 轮次循环（隔离 env 内独立运行），每轮 assistant 响应经由 Post-Generation 管线
            var tools = subEnv.Transient.Tools;
            var toolDefs = tools.Select(t => t.GetDefinition()).ToList();
            var promptCtx = new SubAgentPromptContext(
                subEnv.Transient.Fragments.Select(s => (s.Message, s.From)));

            // 后处理器：始终走后生成管线（对齐主流程，每轮 assistant 响应都触发）。
            // 工具调用也由这棵树里的工具节点执行——它们直接写进虚拟 Chat，这里靠前后 Id 快照找出新增消息。
            Func<ChatMessage, Task<SubAgentPostRound>>? postProcessor = null;
            if (persistent.PostGenerationManager != null)
            {
                var postAgent = Agent.Create("__sub_post__", "");
                postAgent.PostGenerationTreeJson = config.PostGenerationTreeJson ?? "";
                var fragments = subEnv.Transient.Fragments;
                var mgr = persistent.PostGenerationManager;
                var ct = context.CancellationToken;
                var cfgName = config.Name;
                var debug = context.Env.Persistent.DebugOutput;
                var roundTools = tools;
                postProcessor = async msg =>
                {
                    var beforeIds = new HashSet<Guid>(persistent.Chat.AllMessages.Select(m => m.Id));
                    try
                    {
                        var result = await mgr.ExecuteAsync(postAgent, msg, fragments, persistent,
                            new PostPipelineContext { Tools = roundTools }, ct);
                        var appended = persistent.Chat.AllMessages
                            .Where(m => !beforeIds.Contains(m.Id))
                            .ToList();
                        return new SubAgentPostRound
                        {
                            ResponseMessage = result.ResponseMessage,
                            LoopDirective = result.LoopDirective,
                            Appended = appended,
                            Suspension = result.Suspension
                        };
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // 子代理内部的工具/交互被取消：与主流程一致，向上抛而不是伪装成后处理失败。
                        throw;
                    }
                    catch (Exception ex)
                    {
                        debug.Write("PostSubAgentNode", "PostGeneration",
                            $"[PostSubAgentNode] Post-Generation failed for '{cfgName}': {ex.Message}");
                        return new SubAgentPostRound { ResponseMessage = msg };
                    }
                };
            }

            // 环境重建函数：每轮结束后重执行修饰器树。
            // 接收对话增量（assistant + 工具结果等），与种子消息合并后写入虚拟 Chat 的 Messages。
            Func<List<(ChatMessage, PromptBuilder.From)>, Task<List<ContextSegment>>>? rebuildFragments = async (conversation) =>
            {
                var fullChatMessages = new List<Message>();
                fullChatMessages.AddRange(chatMessages);  // 种子消息
                foreach (var a in conversation)
                {
                    var node = new Message
                    {
                        sender = FragmentFromToSender(a.Item2),
                        timestamp = DateTime.Now
                    };
                    node.ApplyChatMessage(a.Item1, replaceImages: true);
                    fullChatMessages.Add(node);
                }

                persistent.Chat.SetLinearMessages(fullChatMessages);
                var newEnv = new PreGenerationEnv(persistent);
                var newCtx = new PreNodeExecutionContext(newEnv, context.CancellationToken);
                await rootNode.ExecuteAsync(newCtx);
                return newEnv.Transient.Fragments.ToList();
            };

            var host = new SubAgentLoopHost(promptCtx, postProcessor, rebuildFragments);
            var loop = new ToolCallLoop();

            try
            {
                var api = subEnv.Transient.API?.ChatClient
                    ?? throw new InvalidOperationException("No API configured for SubAgent.");
                await loop.RunAsync(api, toolDefs, host,
                    maxRounds: MaxIterations,
                    ct: context.CancellationToken);
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fail(NodeErrorCodes.ServiceError,
                    $"[SubAgent Error: {ex.Message}]");
            }
            finally
            {
                // 释放子代理生成期间注册的会话级资源（如 MCP 连接）。
                if (persistent.Resources.Count > 0)
                {
                    try
                    {
                        await persistent.Resources.DisposeAsync();
                    }
                    catch (Exception ex)
                    {
                        context.Env.Persistent.DebugOutput.Write("PostSubAgentNode", "ResourceCleanup",
                            $"[PostSubAgentNode] Generation-scoped resource cleanup failed: {ex}");
                    }
                }
            }

            if (host.Suspension != null)
            {
                return Fail(NodeErrorCodes.CapabilityPolicyUnsupported,
                    loc.Format("node_err.subagent_consume_requires_tool_call", config.Name));
            }

            // 5. 输出格式化，写回 ResponseText
            var mode = !string.IsNullOrWhiteSpace(OutputMode) ? OutputMode : config.OutputMode;
            if (mode == "None")
                return PostNodeResult.SuccessResult();

            var outputText = SubAgent.SubAgentFormatter.Format(mode, host.CurrentContext);
            if (!string.IsNullOrEmpty(outputText))
            {
                context.Env.ResponseText = outputText;
            }

            return PostNodeResult.SuccessResult();
        }

        private static PreGenerationNodeWrapper? ResolveTree(SubAgentConfig config, IKVDataService kvData, IPreGenerationNodeSerializer serializer)
        {
            if (!config.UseSharedPreset && !string.IsNullOrEmpty(config.ModifierTreeJson))
                return serializer.Deserialize(config.ModifierTreeJson);

            if (config.UseSharedPreset && !string.IsNullOrEmpty(config.ModifierPresetId))
            {
                var presets = PipelinePresetStore.ReadAll<PreGenerationPreset>(kvData, GenerationPipeline.PreGeneration);
                var preset = presets.FirstOrDefault(p => p.Id == config.ModifierPresetId);
                if (preset != null)
                    return serializer.Deserialize(preset.RootNodeJson);
            }

            return null;
        }

        private static SubAgentConfig? LoadConfig(IKVDataService kvData, string guid)
        {
            var json = kvData.Read("SubAgent", "configs");
            var configs = JsonConvert.DeserializeObject<List<SubAgentConfig>>(json ?? "[]") ?? [];
            return configs.FirstOrDefault(c => c.Guid.ToString() == guid);
        }

        private PostNodeResult Fail(string code, string message)
        {
            var r = PostNodeResult.Failure(code, message);
            return r;
        }

        private static string FragmentFromToSender(PromptBuilder.From from) => from switch
        {
            PromptBuilder.From.user => Sender.User,
            PromptBuilder.From.system => Sender.System,
            PromptBuilder.From.assistant => Sender.AI,
            PromptBuilder.From.tool_result => Sender.ToolResult,
            _ => Sender.System
        };

        private static Agent CreateVirtualAgent(SubAgentConfig config, Guid guid)
        {
            var agent = Agent.Create(config.Name, "");
            agent.Guid = guid;
            return agent;
        }
    }
}
