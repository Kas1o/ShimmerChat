using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChatLib.Generation;

/// <summary>
/// 当前环境向用户发起交互的能力。工具只依赖这个契约，不知道背后是 UI、父级转发
/// 还是子代理挂起；具体实现由环境构造方决定。
/// </summary>
[CapabilityInfo("user-interaction", NameKey = "capability.user_interaction")]
public interface IUserInteractionCapability : IEnvironmentCapability
{
    Task<ToolInteractionResult> RequestAsync(
        ToolInteractionRequest request, TimeSpan? timeout, CancellationToken ct);
}

/// <summary>标记：该能力会把请求挂起，而不是在同一调用栈内等待结果。</summary>
public interface ISuspendingInteractionCapability : IUserInteractionCapability
{
}

/// <summary>
/// 主对话环境的交互能力：委托宿主的 <see cref="IToolInteractionService"/>，按 ChatGuid 展示。
/// </summary>
public sealed class HostUiInteractionCapability : IUserInteractionCapability
{
    private readonly IToolInteractionService _interactions;
    private readonly Guid _chatGuid;

    public HostUiInteractionCapability(IToolInteractionService interactions, Guid chatGuid)
    {
        _interactions = interactions ?? throw new ArgumentNullException(nameof(interactions));
        _chatGuid = chatGuid;
    }

    public Task<ToolInteractionResult> RequestAsync(
        ToolInteractionRequest request, TimeSpan? timeout, CancellationToken ct)
        => _interactions.RequestAsync(_chatGuid, request, timeout, ct);
}

/// <summary>
/// 子代理的 Passthrough 能力：把请求追加来源标签后委托给父级能力。
/// 它只借用父级实现，不拥有、不释放父级资源。
/// </summary>
public sealed class ForwardingInteractionCapability : IUserInteractionCapability
{
    private readonly IUserInteractionCapability _parent;
    private readonly string _sourceLabel;

    public ForwardingInteractionCapability(IUserInteractionCapability parent, string sourceLabel)
    {
        _parent = parent ?? throw new ArgumentNullException(nameof(parent));
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLabel);
        _sourceLabel = sourceLabel.Trim();
    }

    public Task<ToolInteractionResult> RequestAsync(
        ToolInteractionRequest request, TimeSpan? timeout, CancellationToken ct)
        => _parent.RequestAsync(request.WithSource(_sourceLabel), timeout, ct);
}

/// <summary>
/// 子代理的 Consume 能力：不等待、不伪造答案，只返回 Suspended。
/// 由 ask_user 转成 ToolResult.Suspended，子代理 loop 停止，父 Agent 通过
/// subagent_resume 写回答案后恢复。
/// </summary>
public sealed class SuspendingInteractionCapability : ISuspendingInteractionCapability
{
    public Task<ToolInteractionResult> RequestAsync(
        ToolInteractionRequest request, TimeSpan? timeout, CancellationToken ct)
        => Task.FromResult(new ToolInteractionResult
        {
            Outcome = ToolInteractionOutcome.Suspended
        });
}
