using System.Collections.Concurrent;
using SharperLLM.Util;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.SubAgent.Sessions
{
    /// <summary>
    /// 子智能体一次执行的实时阶段。用于会话面板的「运行监视」，
    /// 只存在于内存，不落盘（落盘的是会话本身与 <see cref="SubAgentSessionStatus"/>）。
    /// </summary>
    public enum SubAgentActivityPhase
    {
        /// <summary>解析修饰器树 / 构建运行环境。</summary>
        Preparing,
        /// <summary>已发出模型请求，等待响应。</summary>
        WaitingForModel,
        /// <summary>模型已在流式返回内容（尚无工具调用）。</summary>
        Streaming,
        /// <summary>本轮响应要求工具调用，正在执行。</summary>
        ToolCalls,
        /// <summary>Consume 交互挂起，等待父 Agent 回答。</summary>
        WaitingForInput,
        /// <summary>正常结束。</summary>
        Completed,
        /// <summary>以失败结束（错误码见 <see cref="SubAgentActivitySnapshot.ErrorCode"/>）。</summary>
        Failed,
        /// <summary>调用被取消。</summary>
        Cancelled,
        /// <summary>
        /// 运行对象被释放但没有上报终态。只可能由控制流漏写引起，
        /// 出现时视为实现缺陷：面板按失败展示，并写一条调试输出。
        /// </summary>
        Abandoned
    }

    /// <summary>一次运行的只读快照，供界面渲染。</summary>
    public sealed record SubAgentActivitySnapshot
    {
        /// <summary>本次运行 Id（同一会话重跑会得到新的运行 Id）。</summary>
        public required Guid RunId { get; init; }

        /// <summary>对应的持久会话 Id；节点型子智能体没有会话，为 null。</summary>
        public Guid? SessionId { get; init; }

        public required Guid ConfigGuid { get; init; }

        public required string ConfigName { get; init; }

        public required string Title { get; init; }

        public required SubAgentActivityPhase Phase { get; init; }

        /// <summary>已发出的模型请求轮次（从 1 开始）。</summary>
        public int Round { get; init; }

        /// <summary>当前（或最近一轮）请求的工具名。</summary>
        public IReadOnlyList<string> PendingTools { get; init; } = Array.Empty<string>();

        /// <summary>流式预览：最近收到的助手文本首行，最多 120 字。</summary>
        public string? Preview { get; init; }

        /// <summary>会话内已落盘的消息数（含种子消息）。</summary>
        public int MessageCount { get; init; }

        public required DateTime StartedAt { get; init; }

        /// <summary>最后一次心跳：任何阶段推进、流式片段、消息落盘都会刷新。</summary>
        public required DateTime LastActivityAt { get; init; }

        public DateTime? FinishedAt { get; init; }

        public string? ErrorCode { get; init; }

        public bool IsTerminal => Phase is SubAgentActivityPhase.Completed
            or SubAgentActivityPhase.Failed
            or SubAgentActivityPhase.Cancelled
            or SubAgentActivityPhase.Abandoned
            or SubAgentActivityPhase.WaitingForInput;

        /// <summary>运行时长；已结束时固定，未结束时按 <paramref name="now"/> 计算。</summary>
        public TimeSpan ElapsedAt(DateTime now) => (FinishedAt ?? now) - StartedAt;

        /// <summary>
        /// 心跳停滞：仍在运行但超过 <see cref="SubAgentActivityRegistry.StaleAfter"/> 没有活动。
        /// 这是「可能卡住」的显式信号，界面必须展示而不是假装正在推进。
        /// </summary>
        public bool IsStale(DateTime now)
            => !IsTerminal && now - LastActivityAt >= SubAgentActivityRegistry.StaleAfter;

        /// <summary>结束到现在的时长；仍在运行时为 null。</summary>
        public TimeSpan? TimeSinceFinished(DateTime now)
            => FinishedAt is { } finished ? now - finished : null;
    }

    /// <summary>
    /// 进行中子智能体运行的进程级登记表。
    /// <para>
    /// <strong>只在内存中，不持久化</strong>：进程重启后为空，这是有意的——旧进程里
    /// 没有走完的运行本来就没有「实时状态」可言，面板会把索引里残留的 Running
    /// 显示成「无活动（可能已中断）」，而不是继续假装它在工作。
    /// </para>
    /// <para>
    /// 键是运行 Id，不是会话 Id：同一会话可以先后有多次运行（续聊、resume），
    /// 已结束的旧运行会保留 <see cref="TerminalRetention"/> 供界面展示收尾结果。
    /// </para>
    /// </summary>
    public static class SubAgentActivityRegistry
    {
        /// <summary>超过这个时长没有心跳就标记为「心跳停滞」。</summary>
        public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(45);

        /// <summary>结束后的运行在登记表里保留多久（让面板能显示「刚刚完成/失败」）。</summary>
        public static readonly TimeSpan TerminalRetention = TimeSpan.FromSeconds(20);

        private static readonly ConcurrentDictionary<Guid, SubAgentActivityRun> Runs = new();

        /// <summary>为一条持久会话登记运行。</summary>
        public static SubAgentActivityRun Begin(SubAgentSession session, IDebugOutputService? debugOutput = null)
        {
            ArgumentNullException.ThrowIfNull(session);
            return Begin(session.ConfigGuid, session.ConfigName, session.Title, session.Id,
                session.Messages.Count, debugOutput);
        }

        /// <summary>登记一次运行。<paramref name="sessionId"/> 为 null 表示节点型子智能体（没有持久会话）。</summary>
        public static SubAgentActivityRun Begin(
            Guid configGuid, string configName, string title, Guid? sessionId, int messageCount,
            IDebugOutputService? debugOutput = null)
        {
            // 顺手清理过期条目：面板没打开时登记表也不能无限增长。
            EvictFinished(DateTime.Now);

            var run = new SubAgentActivityRun(configGuid, configName, title, sessionId, messageCount, debugOutput);
            Runs[run.RunId] = run;
            return run;
        }

        /// <summary>当前所有运行（含刚结束的一小段保留期），按「活跃在前、随后按结束时间倒序」排序。</summary>
        public static IReadOnlyList<SubAgentActivitySnapshot> Snapshot(DateTime now)
        {
            EvictFinished(now);

            var snapshots = new List<SubAgentActivitySnapshot>(Runs.Count);
            foreach (var run in Runs.Values)
                snapshots.Add(run.ToSnapshot());

            snapshots.Sort(static (left, right) =>
            {
                if (left.IsTerminal != right.IsTerminal)
                    return left.IsTerminal ? 1 : -1;

                // 进行中：最近开始的在前（顺序稳定，不会因为心跳交替而抖动）；
                // 已结束：最近结束的在前，让「刚刚完成」紧跟在运行中的任务后面。
                return left.IsTerminal
                    ? (right.FinishedAt ?? right.StartedAt).CompareTo(left.FinishedAt ?? left.StartedAt)
                    : right.StartedAt.CompareTo(left.StartedAt);
            });

            return snapshots;
        }

        /// <summary>把运行从登记表移除（释放时调用）。已结束的条目仍会在保留期内可见。</summary>
        internal static void Forget(Guid runId) => Runs.TryRemove(runId, out _);

        private static void EvictFinished(DateTime now)
        {
            foreach (var pair in Runs)
            {
                var run = pair.Value;
                if (run.IsEvictable(now))
                    Runs.TryRemove(pair.Key, out _);
            }
        }
    }

    /// <summary>
    /// 一次运行的实时状态句柄。由子智能体执行方创建并 Dispose；
    /// 每次阶段推进都会刷新心跳，界面据此判断「还在动」还是「心跳停滞」。
    /// </summary>
    public sealed class SubAgentActivityRun : IDisposable
    {
        /// <summary>流式预览的最小刷新间隔：避免每个 token 都抢锁、也避免界面按 token 频率重绘。</summary>
        private static readonly TimeSpan PreviewThrottle = TimeSpan.FromMilliseconds(250);

        private const int PreviewMaxLength = 120;

        private readonly object _sync = new();
        private readonly IDebugOutputService? _debugOutput;
        private readonly Guid _configGuid;
        private readonly string _configName;
        private readonly string _title;
        private readonly DateTime _startedAt;

        private SubAgentActivityPhase _phase = SubAgentActivityPhase.Preparing;
        private int _round;
        private int _messageCount;
        private IReadOnlyList<string> _pendingTools = Array.Empty<string>();
        private string? _preview;
        private DateTime _lastActivityAt;
        private DateTime _lastPreviewAt = DateTime.MinValue;
        private DateTime? _finishedAt;
        private string? _errorCode;
        private bool _disposed;

        internal SubAgentActivityRun(
            Guid configGuid, string configName, string title, Guid? sessionId, int messageCount,
            IDebugOutputService? debugOutput)
        {
            _configGuid = configGuid;
            _configName = configName;
            _title = title;
            _debugOutput = debugOutput;
            _messageCount = Math.Max(0, messageCount);

            var now = DateTime.Now;
            _startedAt = now;
            _lastActivityAt = now;
            SessionId = sessionId;
        }

        public Guid RunId { get; } = Guid.NewGuid();

        public Guid? SessionId { get; }

        /// <summary>进入某一阶段（不改动轮次与工具信息）。</summary>
        public void Phase(SubAgentActivityPhase phase)
        {
            lock (_sync)
            {
                if (_finishedAt != null)
                    return;
                _phase = phase;
                TouchLocked();
            }
        }

        /// <summary>新一轮模型请求开始：轮次 +1，阶段回到等待模型。</summary>
        public void BeginRound()
        {
            lock (_sync)
            {
                if (_finishedAt != null)
                    return;
                _round++;
                _phase = SubAgentActivityPhase.WaitingForModel;
                TouchLocked();
            }
        }

        /// <summary>
        /// 流式片段。心跳每次都刷新；预览按 <see cref="PreviewThrottle"/> 限流，
        /// 否则每个 token 都抢锁会让子代理本身变慢。
        /// </summary>
        public void ObserveStream(string? text)
        {
            var now = DateTime.Now;
            lock (_sync)
            {
                if (_finishedAt != null)
                    return;

                if (!string.IsNullOrWhiteSpace(text) && now - _lastPreviewAt >= PreviewThrottle)
                {
                    _lastPreviewAt = now;
                    _preview = FirstLine(text, PreviewMaxLength);
                }

                if (_phase is SubAgentActivityPhase.WaitingForModel or SubAgentActivityPhase.Preparing)
                    _phase = SubAgentActivityPhase.Streaming;

                TouchLocked(now);
            }
        }

        /// <summary>本轮响应要求执行这些工具。</summary>
        public void BeginToolCalls(IReadOnlyList<string> toolNames)
        {
            if (toolNames.Count == 0)
                return;

            lock (_sync)
            {
                if (_finishedAt != null)
                    return;
                _pendingTools = [.. toolNames];
                _phase = SubAgentActivityPhase.ToolCalls;
                TouchLocked();
            }
        }

        /// <summary>本轮后处理（工具结果、节点追加消息）已完成，准备下一轮或收尾。</summary>
        public void RoundCompleted()
        {
            lock (_sync)
            {
                if (_finishedAt != null)
                    return;
                _pendingTools = Array.Empty<string>();
                if (_phase is SubAgentActivityPhase.ToolCalls or SubAgentActivityPhase.Streaming)
                    _phase = SubAgentActivityPhase.WaitingForModel;
                TouchLocked();
            }
        }

        /// <summary>一条消息写入会话。</summary>
        public void MessageAppended()
        {
            lock (_sync)
            {
                if (_finishedAt != null)
                    return;
                _messageCount++;
                TouchLocked();
            }
        }

        public void Complete() => Terminate(SubAgentActivityPhase.Completed, null);

        public void Fail(string? errorCode) => Terminate(SubAgentActivityPhase.Failed, errorCode);

        public void Cancel() => Terminate(SubAgentActivityPhase.Cancelled, "CANCELLED");

        /// <summary>Consume 挂起：本次运行结束，但会话仍在等待父 Agent 回答。</summary>
        public void Suspend() => Terminate(SubAgentActivityPhase.WaitingForInput, null);

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;

                if (_finishedAt != null)
                    return;

                // 控制流漏写终态：这是实现缺陷，必须留痕并在界面上按失败展示。
                _phase = SubAgentActivityPhase.Abandoned;
                _finishedAt = DateTime.Now;
                _errorCode = "SUBAGENT_ACTIVITY_ABANDONED";
            }

            _debugOutput?.Write("SubAgentActivity", "Lifecycle",
                $"[SubAgentActivity] Run {RunId:N} for '{_configName}' / session " +
                $"{(SessionId?.ToString("N") ?? "<none>")} was released without a terminal state; " +
                "marked abandoned (a caller path is missing an explicit Complete/Fail/Suspend/Cancel).");
        }

        internal bool IsEvictable(DateTime now)
        {
            lock (_sync)
                return _finishedAt is { } finished
                    && now - finished >= SubAgentActivityRegistry.TerminalRetention;
        }

        internal SubAgentActivitySnapshot ToSnapshot()
        {
            lock (_sync)
            {
                return new SubAgentActivitySnapshot
                {
                    RunId = RunId,
                    SessionId = SessionId,
                    ConfigGuid = _configGuid,
                    ConfigName = _configName,
                    Title = _title,
                    Phase = _phase,
                    Round = _round,
                    PendingTools = _pendingTools,
                    Preview = _preview,
                    MessageCount = _messageCount,
                    StartedAt = _startedAt,
                    LastActivityAt = _lastActivityAt,
                    FinishedAt = _finishedAt,
                    ErrorCode = _errorCode
                };
            }
        }

        private void Terminate(SubAgentActivityPhase phase, string? errorCode)
        {
            lock (_sync)
            {
                if (_finishedAt != null)
                    return;
                _phase = phase;
                _errorCode = errorCode;
                _finishedAt = DateTime.Now;
                _lastActivityAt = _finishedAt.Value;
            }
        }

        private void TouchLocked() => TouchLocked(DateTime.Now);

        private void TouchLocked(DateTime now) => _lastActivityAt = now;

        private static string FirstLine(string text, int maxLength)
        {
            var line = text.AsSpan();
            var newline = line.IndexOfAny('\r', '\n');
            if (newline >= 0)
                line = line[..newline];

            var trimmed = line.Trim();
            if (trimmed.IsEmpty)
                return "";

            return trimmed.Length <= maxLength
                ? trimmed.ToString()
                : string.Concat(trimmed[..maxLength], "…");
        }
    }
}
