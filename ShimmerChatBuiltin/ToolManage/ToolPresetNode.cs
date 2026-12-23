using Newtonsoft.Json;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.ToolManage
{
    /// <summary>
    /// 从 KVData 中加载工具预设。PresetId 为空时使用 IsDefault 预设，否则按 ID 匹配。
    /// </summary>
    [NodeInfo("node.tool_preset", Icon = "📦", Color = "var(--node-link)", CategoryKeys = ["category.tool", "category.preset"], DescriptionKey = "node.tool_preset.desc")]
    public class ToolPresetNode : IPreGenerationNode
    {

        [NodeProperty("prop.tool_preset.preset_id", HintKey = "prop.tool_preset.preset_id.hint",
            OptionsKey = "tool_presets", OptionsSearchable = true, ShowOptionDescription = true,
            OptionsDefaultLabelKey = "editor.tool_preset.default_option")]
        public string PresetId { get; set; } = "";

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;
            var kvData = context.Env.Persistent.KVData;
            var json = kvData.Read("ToolPresets", "__presets__");
            if (string.IsNullOrEmpty(json))
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.PresetNotFound,
                    loc["node_err.tool_preset_none"]));

            var presets = JsonConvert.DeserializeObject<List<ToolPreset>>(json);
            if (presets == null || presets.Count == 0)
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.PresetNotFound,
                    loc["node_err.tool_preset_empty"]));

            ToolPreset? preset;
            if (string.IsNullOrWhiteSpace(PresetId))
                preset = presets.FirstOrDefault(p => p.IsDefault);
            else
                preset = presets.FirstOrDefault(p => p.Id == PresetId);

            if (preset == null)
                return Task.FromResult(NodeResult.Failure(
                    NodeErrorCodes.PresetNotFound,
                    loc.Format("node_err.tool_preset_not_found", string.IsNullOrWhiteSpace(PresetId) ? "(default)" : PresetId)));

            foreach (var typeName in preset.EnabledToolTypeNames)
            {
                var meta = context.Env.Persistent.ToolRegistry.FindByName(typeName);
                if (meta == null)
                {
                    // 插件被移除时预设里可能残留工具名：跳过但必须留痕，不能静默。
                    context.Env.Persistent.DebugOutput.Write("ToolPresetNode", "ToolSet",
                        $"[{context.CurrentNodeName}] tool '{typeName}' is not registered; skipped.");
                    continue;
                }

                var created = context.Env.Persistent.ToolRegistry.TryCreateInstance(
                    meta.Type, context.Env.Persistent);

                switch (created.Status)
                {
                    case ToolCreateStatus.Ok when created.Tool != null:
                        context.Env.Transient.Tools.AddWithCompanions(created.Tool, context.Env.Persistent);
                        break;

                    case ToolCreateStatus.CapabilityUnavailable:
                    {
                        var capability = created.MissingCapability;
                        var capabilityName = capability == null
                            ? "unknown"
                            : capability.NameKey != null
                                ? loc[capability.NameKey]
                                : capability.Id;

                        return Task.FromResult(NodeResult.Failure(
                            NodeErrorCodes.ToolCapabilityUnavailable,
                            loc.Format("node_err.tool_preset_capability_unavailable",
                                loc[meta.NameKey], capabilityName,
                                context.Env.Persistent.Environment.Display),
                            details: created.Error?.ToString()));
                    }

                    default:
                        return Task.FromResult(NodeResult.Failure(
                            NodeErrorCodes.ToolNotFound,
                            loc.Format("node_err.tool_preset_create_failed", loc[meta.NameKey]),
                            details: created.Error?.ToString()));
                }
            }

            return Task.FromResult(NodeResult.SuccessResult());
        }
    }
}
