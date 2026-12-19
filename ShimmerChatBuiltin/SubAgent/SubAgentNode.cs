using System.Collections.ObjectModel;
using Newtonsoft.Json;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.SubAgent
{
    [NodeInfo("node.sub_agent", Icon = "🤖", Color = "var(--node-subagent)", CategoryKeys = ["category.flow", "category.sub_agent"])]
    public class SubAgentNode : IPreGenerationNode
    {

        [NodeProperty("editor_subagent.label", HintKey = "editor_subagent.select_hint", Order = -1,
            OptionsKey = "subagent_configs", ShowOptionDescription = true,
            OptionsDefaultLabelKey = "editor_subagent.disabled_option")]
        public string ConfigGuid { get; set; } = "";

        [NodeProperty("prop.sub_agent.output_mode", HintKey = "prop.sub_agent.output_mode.hint",
            OptionsKey = "subagent_output_modes", ShowOptionDescription = true,
            OptionsDefaultLabelKey = "editor_subagent.inherit_option")]
        public string OutputMode { get; set; } = "";

        [NodeProperty("prop.sub_agent.max_iterations", HintKey = "prop.sub_agent.max_iterations.hint")]
        public int MaxIterations { get; set; } = Int32.MaxValue;

        [NodeProperty("prop.sub_agent.shared_guid", HintKey = "prop.sub_agent.shared_guid.hint")]
        public bool SharedGuid { get; set; } = false;

        public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;

            if (string.IsNullOrWhiteSpace(ConfigGuid))
                return NodeResult.SuccessResult();

            var kvData = context.Env.Persistent.KVData;
            var config = LoadConfig(kvData, ConfigGuid);
            if (config == null)
                return NodeResult.Failure(NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.subagent_config_not_found", ConfigGuid));

            var rootNode = ResolveTree(config, kvData, context.Env.Persistent.Serializer);
            if (rootNode == null)
                return NodeResult.Failure(NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.subagent_no_tree", config.Name));

            if (config.InteractionPolicy == CapabilityPolicy.Consume)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.CapabilityPolicyUnsupported,
                    loc.Format("node_err.subagent_consume_requires_tool_call", config.Name));
            }

            var agentGuid = SharedGuid ? context.Env.Persistent.AgentGuid : config.Guid;
            GenerationContext childContext;
            try
            {
                childContext = GenerationContextFactory.DeriveForSubAgent(
                    context.Env.Persistent.Context,
                    new GenerationEnvironmentDescriptor(
                        GenerationOrigin.SubAgent, context.Env.Persistent.ChatGuid, agentGuid,
                        SourceId: config.Guid.ToString(), DisplayName: config.Name),
                    config.InteractionPolicy,
                    config.Name);
            }
            catch (CapabilityUnavailableException ex)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ToolCapabilityUnavailable,
                    loc.Format("node_err.subagent_capability_unavailable", config.Name, ex.Message),
                    details: ex.ToString());
            }

            // 1. 创建隔离的 PreGenerationEnv，将父级 Fragments 转为临时对话写入虚拟 Chat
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
            foreach (var seg in context.Env.Transient.Fragments)
            {
                var node = new Message
                {
                    sender = FragmentFromToSender(seg.From),
                    timestamp = DateTime.Now
                };
                node.ApplyChatMessage(seg.Message, replaceImages: true);
                chatMessages.Add(node);
            }
            persistent.Chat.SetLinearMessages(chatMessages);

            // 2. 执行 SubAgent 修饰器树（树产物追加在历史之后）
            try
            {
                var ctx = new PreNodeExecutionContext(subEnv, context.CancellationToken);
                var result = await rootNode.ExecuteAsync(ctx);
                if (!result.Success)
                    return NodeResult.Failure(NodeErrorCodes.ServiceError,
                        loc.Format("node_err.subagent_tree_failed", result.Message));
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                // 用户取消：不要伪装成"子代理树失败"，由宿主按取消收尾。
                throw;
            }
            catch (Exception ex)
            {
                return NodeResult.Failure(NodeErrorCodes.ServiceError,
                    loc.Format("node_err.subagent_tree_failed", ex.Message));
            }

            // 3. API：由修饰器树中的 APISelectNode 设置
            if (subEnv.Transient.API == null)
                return NodeResult.Failure(NodeErrorCodes.ApiUnavailable,
                    loc["node_err.subagent_no_api"]);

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
                        debug.Write("SubAgentNode", "PostGeneration",
                            $"[SubAgentNode] Post-Generation failed for '{cfgName}': {ex.Message}");
                        return new SubAgentPostRound { ResponseMessage = msg };
                    }
                };
            }

            // 环境重建函数：每轮结束后重执行修饰器树。
            // 接收对话增量（assistant + 工具结果等），与种子消息合并后写入虚拟 Chat 的 Messages，
            // 让 AppendChatMessagesNode 等节点从 Chat 统一加载完整上下文。
            Func<List<(ChatMessage, PromptBuilder.From)>, Task<List<ContextSegment>>>? rebuildFragments = async (conversation) =>
            {
                var fullChatMessages = new List<Message>();
                fullChatMessages.AddRange(chatMessages);  // 种子消息（来自父级 Fragments）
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
                return NodeResult.Failure(NodeErrorCodes.ServiceError,
                    $"[SubAgent Error: {ex.Message}]");
            }
            finally
            {
                // 释放子代理生成期间注册的会话级资源（如 MCP 连接）。
                await DisposeSubEnvResourcesAsync(persistent, context.Env.Persistent.DebugOutput);
            }

            if (host.Suspension != null)
            {
                // 节点型子代理没有父 Agent 轮次；Consume 已在入口拒绝。这里是契约防御。
                return NodeResult.Failure(
                    NodeErrorCodes.CapabilityPolicyUnsupported,
                    loc.Format("node_err.subagent_consume_requires_tool_call", config.Name));
            }

            // 5. 输出格式化，注入父级上下文
            var mode = !string.IsNullOrWhiteSpace(OutputMode) ? OutputMode : config.OutputMode;
            if (mode == "None")
                return NodeResult.SuccessResult();

            var outputText = SubAgent.SubAgentFormatter.Format(mode, host.CurrentContext);
            if (!string.IsNullOrEmpty(outputText))
            {
                context.Env.Transient.Fragments.Add(new ContextSegment
                {
                    SourceType = typeof(SubAgentNode),
                    Message = new ChatMessage { Content = outputText },
                    From = PromptBuilder.From.assistant,
                    Metadata = new Dictionary<string, object>
                    {
                        ["subAgentName"] = config.Name,
                        ["outputMode"] = mode
                    }
                });
            }

            return NodeResult.SuccessResult();
        }

        private static async Task DisposeSubEnvResourcesAsync(PersistentEnv persistent, IDebugOutputService debug)
        {
            if (persistent.Resources.Count == 0) return;

            try
            {
                await persistent.Resources.DisposeAsync();
            }
            catch (Exception ex)
            {
                // 子代理收尾失败不应影响父级生成，但必须留痕。
                debug.Write("SubAgentNode", "ResourceCleanup",
                    $"[SubAgentNode] Generation-scoped resource cleanup failed: {ex}");
            }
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
