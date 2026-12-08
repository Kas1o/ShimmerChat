using ShimmerChatLib.Generation.ToolUi;

namespace ShimmerChatLib.Generation;

/// <summary>
/// 工具执行的控制信号：当前子代理 loop 必须在此 tool call 上挂起，
/// 把问题交回父 Agent；父 Agent 回答后通过 subagent_resume 恢复。
/// <para>
/// 它不是工具结果，不写进对话、不给模型看；只允许在支持 continuation 的
/// 子代理 loop（subagent_call）中传播。CodeAct/包装工具等无法恢复调用栈的边界必须显式失败。
/// </para>
/// </summary>
public sealed class ToolSuspension
{
    public required string ToolCallId { get; init; }

    public required string ToolName { get; init; }

    public required ToolInteractionRequest Request { get; init; }

    public TimeSpan? RequestedTimeout { get; init; }
}
