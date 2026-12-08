using Newtonsoft.Json;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.SubAgent
{
    /// <summary>
    /// 将指定的 SubAgent 配置注册到共享的 SubAgentToolV2 实例中。
    /// 多个 SubAgentToolNode 共享同一个工具，每个添加一个 SubAgent。
    /// </summary>
    [NodeInfo("node.sub_agent_tool", Icon = "🔧", Color = "var(--node-subagent)", CategoryKeys = ["category.tool", "category.sub_agent"])]
    public class SubAgentToolNode : IPreGenerationNode
    {

        [NodeProperty("editor_subagent.label", HintKey = "editor_subagent.select_hint", Order = -1,
            OptionsKey = "subagent_configs", ShowOptionDescription = true,
            OptionsDefaultLabelKey = "editor_subagent.disabled_option")]
        public string ConfigGuid { get; set; } = "";

        /// <summary>
        /// true（默认）= 子代理继承父级 AgentGuid；false = 用 <see cref="SubAgentConfig.Guid"/>
        /// 作为独立 Agent 身份，语义与 <c>SubAgentNode.SharedGuid</c> 相同。
        /// </summary>
        [NodeProperty("prop.sub_agent_tool.shared_agent_guid", HintKey = "prop.sub_agent_tool.shared_agent_guid.hint")]
        public bool SharedAgentGuid { get; set; } = true;

        /// <summary>
        /// true（默认）= 子代理继承父级 ChatGuid；false = 用会话 Id 作为独立 Chat 作用域，
        /// 即变量/记忆等 Chat 级状态每个会话一份。
        /// </summary>
        [NodeProperty("prop.sub_agent_tool.shared_chat_guid", HintKey = "prop.sub_agent_tool.shared_chat_guid.hint")]
        public bool SharedChatGuid { get; set; } = true;

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;

            if (string.IsNullOrWhiteSpace(ConfigGuid))
                return Task.FromResult(NodeResult.SuccessResult());

            var kvData = context.Env.Persistent.KVData;

            var config = LoadConfig(kvData, ConfigGuid);
            if (config == null)
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.subagent_tool_config_not_found", ConfigGuid)));

            // 查找或创建 SubAgentToolV2 单例
            var tool = context.Env.Transient.Tools.OfType<SubAgentToolV2>().FirstOrDefault();
            if (tool == null)
            {
                var p = context.Env.Persistent;
                tool = new SubAgentToolV2(
                    kvData,
                    p.ToolRegistry, p.ChatGuid, p.AgentGuid,
                    p.Serializer, p.LocService, p.DebugOutput,
                    p.PostGenerationManager, p.Services, p.Context);
                context.Env.Transient.Tools.Add(tool);
            }

            if (context.Env.Transient.Tools.OfType<SubAgentResumeToolV2>().FirstOrDefault() == null)
                context.Env.Transient.Tools.Add(new SubAgentResumeToolV2(tool));

            tool.AddSubAgent(config, new SubAgentToolOptions
            {
                SharedAgentGuid = SharedAgentGuid,
                SharedChatGuid = SharedChatGuid
            });
            return Task.FromResult(NodeResult.SuccessResult());
        }

        private static SubAgentConfig? LoadConfig(IKVDataService kvData, string guid)
        {
            var json = kvData.Read("SubAgent", "configs");
            var configs = JsonConvert.DeserializeObject<List<SubAgentConfig>>(json ?? "[]") ?? [];
            return configs.FirstOrDefault(c => c.Guid.ToString() == guid);
        }
    }
}
