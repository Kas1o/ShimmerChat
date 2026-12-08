using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.SubAgent
{
    public class SubAgentConfig
    {
        public string Name { get; set; } = "";
        public Guid Guid { get; set; } = Guid.NewGuid();
        public bool UseSharedPreset { get; set; } = true;
        public string ModifierPresetId { get; set; } = "";
        public string OutputMode { get; set; } = "LastMessage";

        /// <summary>
        /// 子代理边界的交互能力策略。默认 None（保持旧行为）；Consume 只支持 subagent_call，
        /// 会挂起子代理并由父 Agent 通过 subagent_resume 回答。
        /// </summary>
        public CapabilityPolicy InteractionPolicy { get; set; } = CapabilityPolicy.None;

        /// <summary>
        /// 是否在 <c>subagent_call</c> 的工具返回里附带子代理的思考内容（信封的 <c>thinking</c> 数组）。
        /// 与输出模式互不替换：只在输出模式不为 <c>None</c> 时生效；对 SubAgentNode / PostSubAgentNode
        /// 的片段输出无影响（那两条路径只注入文本）。
        /// </summary>
        public bool IncludeThinking { get; set; }

        /// <summary>
        /// 私有修饰器树（Pre-Generation）的 JSON 序列化。
        /// 非空时优先于 ModifierPresetId，对标 Agent.PreGenerationTreeJson。
        /// </summary>
        public string? ModifierTreeJson { get; set; }

        /// <summary>
        /// 后生成管线树的 JSON 序列化。
        /// 非空时在 ToolCallLoop 之后执行 Post-Generation 管线处理响应文本。
        /// 对标 Agent.PostGenerationTreeJson。
        /// </summary>
        public string? PostGenerationTreeJson { get; set; }

        /// <summary>收藏标记；只影响子智能体选择器与检索列表的排序。</summary>
        public bool Pinned { get; set; }

        /// <summary>复制一份配置；Guid 由调用方重新分配。</summary>
        public SubAgentConfig Clone() => new()
        {
            Name = Name,
            Guid = Guid.Empty,
            UseSharedPreset = UseSharedPreset,
            ModifierPresetId = ModifierPresetId,
            OutputMode = OutputMode,
            IncludeThinking = IncludeThinking,
            ModifierTreeJson = ModifierTreeJson,
            PostGenerationTreeJson = PostGenerationTreeJson,
            InteractionPolicy = InteractionPolicy,
            Pinned = Pinned
        };
    }
}
