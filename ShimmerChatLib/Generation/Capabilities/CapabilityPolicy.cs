namespace ShimmerChatLib.Generation;

/// <summary>
/// 子代理边界对单个能力的处理策略。默认 <see cref="None"/>（最小权限，保持旧行为）。
/// </summary>
public enum CapabilityPolicy
{
    /// <summary>无：能力不进入子环境；依赖它的工具在构造期失败。</summary>
    None = 0,

    /// <summary>
    /// 消耗：在当前边界安装 handler。交互能力的 handler 是「挂起子代理、由父 Agent 回答、再恢复」；
    /// 不能实现为自动 skip 或固定答案。
    /// </summary>
    Consume = 1,

    /// <summary>透传：包装调用方（父级）的环境能力，在同一调用栈内上抛。</summary>
    Passthrough = 2
}
