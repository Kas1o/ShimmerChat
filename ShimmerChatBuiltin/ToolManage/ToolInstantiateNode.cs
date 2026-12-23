using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.ToolManage
{
    /// <summary>
    /// 通过 IAutoCreateToolV2.Create(PersistentEnv) 实例化工具并加入 Tools 列表。
    /// 只处理实现了 IAutoCreateToolV2 的类型。
    /// </summary>
    [NodeInfo("node.instantiate_tool", Icon = "⚙", Color = "var(--node-tool)", CategoryKeys = ["category.tool"])]
    public class ToolInstantiateNode : IPreGenerationNode
    {

        /// <summary>
        /// IAutoCreateToolV2 实现的完整类型名
        /// </summary>
        [NodeProperty("editor_tool_instantiate.select_tool",
            OptionsKey = "tool_types", OptionsSearchable = true, ShowOptionDescription = true,
            OptionsDefaultLabelKey = "node_editor.option_none")]
        public string ToolTypeName { get; set; } = "";

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;

            if (string.IsNullOrWhiteSpace(ToolTypeName))
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.ToolNotFound,
                    loc["node_err.tool_instantiate_empty"]));

            var result = context.Env.Persistent.ToolRegistry.TryCreateInstance(
                ToolTypeName, context.Env.Persistent);

            switch (result.Status)
            {
                case ToolCreateStatus.Ok when result.Tool != null:
                    context.Env.Transient.Tools.AddWithCompanions(result.Tool, context.Env.Persistent);
                    return Task.FromResult(NodeResult.SuccessResult());

                case ToolCreateStatus.CapabilityUnavailable:
                {
                    var capability = result.MissingCapability;
                    var capabilityName = capability == null
                        ? "unknown"
                        : capability.NameKey != null
                            ? loc[capability.NameKey]
                            : capability.Id;

                    return Task.FromResult(NodeResult.Failure(
                        NodeErrorCodes.ToolCapabilityUnavailable,
                        loc.Format("node_err.tool_capability_unavailable",
                            ToolTypeName, capabilityName, context.Env.Persistent.Environment.Display),
                        details: result.Error?.ToString()));
                }

                case ToolCreateStatus.TypeNotFound:
                case ToolCreateStatus.NotAutoCreate:
                    return Task.FromResult(NodeResult.Failure(
                        NodeErrorCodes.ToolNotFound,
                        loc.Format("node_err.tool_instantiate_type_not_found", ToolTypeName),
                        details: result.Error?.ToString()));

                default:
                    return Task.FromResult(NodeResult.Failure(
                        NodeErrorCodes.ToolNotFound,
                        loc.Format("node_err.tool_instantiate_create_failed", ToolTypeName),
                        details: result.Error?.ToString()));
            }
        }
    }
}
