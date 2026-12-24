using System.Threading;
using SharperLLM.API;
using SharperLLM.Util;

namespace ShimmerChatLib.Generation;

/// <summary>
/// 生成会话状态持有者。与页面生命周期解耦，离开页面后生成继续运行。
/// 会话持有 Chat 和 Agent 的引用，页面可通过 Chat.Messages 获取最新消息列表。
/// </summary>
public class GenerationSession
{
    private readonly object _runGate = new();
    private readonly List<GenerationRun> _runs = new();
    private long _runSequence;
    private long _activeRunId;

    /// <summary>关联的 Chat GUID</summary>
    public string ChatGuid { get; }

    /// <summary>关联的 Agent GUID</summary>
    public string AgentGuid { get; }

    /// <summary>会话是否正在活跃运行</summary>
    public bool IsActive { get; internal set; }

    /// <summary>当前生成阶段：pre / gen / post / null(已完成)</summary>
    public string? Phase { get; internal set; }

    /// <summary>会话启动时间</summary>
    public DateTime StartedAt { get; }

    /// <summary>
    /// 会话持有的 Chat 引用。活跃会话期间，消息会直接操作此 Chat。
    /// 页面可绑定 Chat.Messages 进行显示。
    /// </summary>
    public Chat? Chat { get; internal set; }

    /// <summary>
    /// 会话持有的 Agent 引用。
    /// </summary>
    public Agent? Agent { get; internal set; }

    internal Task? RunningTask { get; set; }

    /// <summary>UI 状态变更通知（页面调用 InvokeAsync(StateHasChanged)）</summary>
    public event Action? StateChanged;

    /// <summary>请求滚动到底部</summary>
    public event Action? ScrollRequested;

    /// <summary>错误通知（message, title）</summary>
    public event Action<string, string>? ErrorOccurred;

    /// <summary>AI 消息完成通知（用于 ChatPluginPanelContainer）</summary>
    public event Action<Message>? AgentMessageCompleted;

    /// <summary>工具结果通知（用于 ChatPluginPanelContainer）</summary>
    public event Action<Message>? ToolResultAdded;

    /// <summary>用户消息通知（用于 ChatPluginPanelContainer）</summary>
    public event Action<Message>? UserMessageAdded;

    /// <summary>生成完成通知（用于桌面通知等）</summary>
    public event Action? GenerationCompleted;

    internal GenerationSession(string chatGuid, string agentGuid)
    {
        ChatGuid = chatGuid;
        AgentGuid = agentGuid;
        StartedAt = DateTime.Now;
    }

    /// <summary>
    /// 一次生成运行。令牌、写代际和当前 AI 消息 Id 全部按运行隔离：
    /// 旧运行即使在被取消后还活着，也不能用新运行的令牌或消息目标继续写。
    /// </summary>
    internal sealed class GenerationRun
    {
        internal long Id { get; init; }
        internal CancellationTokenSource Cts { get; init; } = null!;
        internal ChatWriteLease WriteLease { get; init; } = null!;
        internal Task? RunningTask { get; set; }
        public CancellationToken Token => Cts.Token;

        /// <summary>本次运行正在生成的 AI 消息 Id（仅该运行的回调可见）。</summary>
        internal Guid GeneratingMessageId { get; set; }
    }

    internal GenerationRun? CurrentRun
    {
        get
        {
            lock (_runGate)
                return _runs.FirstOrDefault(r => r.Id == _activeRunId);
        }
    }

    public void Cancel()
    {
        GenerationRun[] runs;
        lock (_runGate)
            runs = _runs.ToArray();

        // 取消所有仍登记在册的运行，而不是只取消最后一次 ResetCts 后的那一个。
        // 超时后被遗留的旧任务仍必须收到取消；否则新生成开始时它会彻底失去可取消入口。
        foreach (var run in runs)
        {
            try { run.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// 开始一轮新的运行并把它设为当前运行。旧运行仍可能活着（不响应取消），
    /// 因此每次运行都领取独立的取消源和 Chat 写代际。
    /// </summary>
    internal GenerationRun BeginRun(CancellationToken externalToken, ChatWriteLease writeLease)
    {
        lock (_runGate)
        {
            var cts = externalToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                : new CancellationTokenSource();
            var run = new GenerationRun
            {
                Id = ++_runSequence,
                Cts = cts,
                WriteLease = writeLease
            };
            _runs.Add(run);
            _activeRunId = run.Id;
            return run;
        }
    }

    internal bool IsRunCurrent(GenerationRun run)
    {
        lock (_runGate)
            return _activeRunId == run.Id;
    }

    /// <summary>
    /// 停止等待超时后把仍在运行的任务移出当前运行集合，让它之后的回调与收尾
    /// 都按旧运行处理；取消源仍由该任务自己的 finally 在真正结束时释放。
    /// </summary>
    internal bool AbandonRun(GenerationRun run)
    {
        lock (_runGate)
        {
            if (_activeRunId != run.Id)
                return false;

            _runs.Remove(run);
            _activeRunId = 0;
            return true;
        }
    }

    /// <summary>
    /// 结束一次运行并返回它是否仍是当前运行。旧运行收尾时只能清理自己的句柄，
    /// 不能清空、取消或通知属于新运行的会话状态。
    /// </summary>
    internal bool EndRun(GenerationRun run)
    {
        lock (_runGate)
        {
            bool wasCurrent = _activeRunId == run.Id;
            _runs.Remove(run);
            if (wasCurrent)
                _activeRunId = 0;

            run.Cts.Dispose();
            return wasCurrent;
        }
    }

    internal void NotifyStateChanged() => StateChanged?.Invoke();
    internal void NotifyScrollRequested() => ScrollRequested?.Invoke();
    internal void NotifyError(string message, string title) => ErrorOccurred?.Invoke(message, title);
    internal void NotifyAgentMessageCompleted(Message msg) => AgentMessageCompleted?.Invoke(msg);
    internal void NotifyToolResultAdded(Message msg) => ToolResultAdded?.Invoke(msg);
    internal void NotifyUserMessageAdded(Message msg) => UserMessageAdded?.Invoke(msg);
    internal void NotifyGenerationCompleted() => GenerationCompleted?.Invoke();
}
