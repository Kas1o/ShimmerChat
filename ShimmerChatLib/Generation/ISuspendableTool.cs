namespace ShimmerChatLib.Generation;

/// <summary>
/// 可挂起工具的可选标记。执行节点在「一轮有多个 tool call」时用它预检，
/// 避免执行到一半才发现某个调用要挂起、留下半轮历史。
/// </summary>
public interface ISuspendableTool
{
    /// <summary>当前实例/配置是否可能返回 <see cref="ToolResultStatus.Suspended"/>。</summary>
    bool CanSuspend { get; }
}
