using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Singletons;

/// <summary>
/// 后台生成会话服务。管理所有活跃的生成会话，与页面生命周期解耦。
/// 注册为 Singleton，离开页面后生成继续运行，返回时可恢复状态。
/// </summary>
public class GenerationSessionService
{
    private readonly ConcurrentDictionary<string, GenerationSession> _sessions = new();
    private readonly IGenerationManagerV2 _generationManager;
    private readonly IMessageStoreService _messageStore;
    private readonly IKVDataService _kvData;
    private readonly ILocService _loc;
    private readonly IToolInteractionService _toolInteractions;
    private readonly ILogger<GenerationSessionService> _logger;

    /// <summary>停止生成时等待后台任务收尾的上限。工具违约（不响应取消）不得拖住渲染线程。</summary>
    private static readonly TimeSpan StopWaitLimit = TimeSpan.FromSeconds(2);

    public GenerationSessionService(
        IGenerationManagerV2 generationManager,
        IMessageStoreService messageStore,
        IKVDataService kvData,
        ILocService loc,
        IToolInteractionService toolInteractions,
        ILogger<GenerationSessionService> logger)
    {
        _generationManager = generationManager;
        _messageStore = messageStore;
        _kvData = kvData;
        _loc = loc;
        _toolInteractions = toolInteractions;
        _logger = logger;
    }

    /// <summary>
    /// 获取指定 Chat 的活跃会话，不存在则返回 null。
    /// </summary>
    public GenerationSession? GetSession(string chatGuid)
    {
        _sessions.TryGetValue(chatGuid, out var session);
        return session;
    }

    /// <summary>
    /// 获取或创建会话。
    /// </summary>
    public GenerationSession GetOrCreateSession(string chatGuid, string agentGuid)
    {
        return _sessions.GetOrAdd(chatGuid, _ => new GenerationSession(chatGuid, agentGuid));
    }

    /// <summary>
    /// 取消之前的生成并重置会话（用于发送新消息、重新生成等场景）。
    /// <para>
    /// 必须 async：工具可能正处于"等待用户输入"的无限等待中，同步阻塞会把渲染线程一起冻住，
    /// 而解冻它的按钮（提交交互）恰好排在同一个渲染线程上。等待有上限，超时只记录不抛出。
    /// </para>
    /// </summary>
    public async Task CancelPreviousGenerationAsync(string chatGuid)
    {
        if (!_sessions.TryGetValue(chatGuid, out var session) || !session.IsActive)
            return;

        // 先取消令牌，再清理待回答交互：
        // 顺序反过来会给"等待用户输入"的工具一个在取消生效前返回结果、把状态写进对话的窗口。
        var run = session.CurrentRun;
        session.Cancel();
        CancelPendingInteractions(session, "generation_cancelled");
        var running = run?.RunningTask ?? session.RunningTask;
        var timedOut = false;
        if (running != null)
        {
            try
            {
                await running.WaitAsync(StopWaitLimit);
            }
            catch (TimeoutException)
            {
                timedOut = true;
                // 工具违约（不响应取消）：记录并继续清理，绝不在此无限等待
                _logger.LogError(
                    "[GenerationSessionService] Session {ChatGuid} did not stop within {Seconds}s; " +
                    "a tool is ignoring cancellation. Continuing with cleanup, the task is left running.",
                    chatGuid, StopWaitLimit.TotalSeconds);
            }
            catch (Exception)
            {
                // 取消导致的异常是预期结果
            }
        }

        if (timedOut && run != null && session.AbandonRun(run))
        {
            // 超时任务已被移出当前运行；立刻推进写代际，使它之后的任何写入都被拒绝，
            // 而不是等到下一次生成开始才失效。同一 Chat 实例上的 UI 写入仍持有最新代际。
            session.Chat?.ClaimWriteLease();
            session.IsActive = false;
            session.Phase = null;
            if (session.Chat != null)
                FinalizeInterruptedMessages(session.Chat, "generation_replaced");
            session.NotifyStateChanged();
            session.NotifyGenerationCompleted();
        }
        // 等待期间可能已经有新运行接管会话；旧运行的清理不能改写新运行的状态，
        // 也不能把新运行的消息标成 Completed。
        else if (run == null || session.IsRunCurrent(run))
        {
            session.IsActive = false;
            session.Phase = null;

            // 标记生成中的消息为已完成
            if (session.Chat != null)
                FinalizeInterruptedMessages(session.Chat, "generation_replaced");
        }
    }

    /// <summary>
    /// 停止生成（用户点击停止按钮）。
    /// </summary>
    public async Task StopGeneration(string chatGuid)
    {
        if (!_sessions.TryGetValue(chatGuid, out var session) || !session.IsActive)
            return;

        // 与 CancelPreviousGenerationAsync 相同：取消令牌先于清理待回答交互，
        // 避免工具在取消生效前把"已取消"当成正常结果写回对话。
        var run = session.CurrentRun;
        session.Cancel();
        CancelPendingInteractions(session, "generation_stopped");
        var running = run?.RunningTask ?? session.RunningTask;
        var timedOut = false;
        if (running != null)
        {
            try
            {
                await running.WaitAsync(StopWaitLimit);
            }
            catch (TimeoutException)
            {
                timedOut = true;
                _logger.LogError(
                    "[GenerationSessionService] Session {ChatGuid} did not stop within {Seconds}s; " +
                    "a tool is ignoring cancellation. Continuing with cleanup, the task is left running.",
                    chatGuid, StopWaitLimit.TotalSeconds);
            }
            catch (Exception)
            {
                // 取消导致的异常是预期结果
            }
        }

        if (timedOut && run != null && session.AbandonRun(run))
        {
            // 与 CancelPreviousGenerationAsync 相同：停止返回后旧任务立即失去写所有权，
            // 即使它稍后才从阻塞调用中恢复，也不能再改动已停止的对话。
            session.Chat?.ClaimWriteLease();
            session.IsActive = false;
            session.Phase = null;
            if (session.Chat != null)
                FinalizeInterruptedMessages(session.Chat, "generation_stopped");
            session.NotifyStateChanged();
            session.NotifyGenerationCompleted();
        }
        else if (run == null || session.IsRunCurrent(run))
        {
            session.IsActive = false;
            session.Phase = null;

            if (session.Chat != null)
                FinalizeInterruptedMessages(session.Chat, "generation_stopped");

            session.NotifyStateChanged();
        }
    }

    /// <summary>
    /// 清理已完成的会话。
    /// </summary>
    public void CleanupSession(string chatGuid)
    {
        if (_sessions.TryGetValue(chatGuid, out var session) && !session.IsActive)
        {
            _sessions.TryRemove(chatGuid, out _);
        }
    }

    /// <summary>
    /// 取消该会话正在等待回答的工具交互。工具在 <c>ExecuteAsync</c> 内部等待，
    /// 不打断它们的话，取消令牌之外没有任何东西能唤醒它们。
    /// </summary>
    private void CancelPendingInteractions(GenerationSession session, string reason)
    {
        if (session.Chat is { } chat)
        {
            _toolInteractions.CancelAll(chat.Guid, reason);
            return;
        }

        if (Guid.TryParse(session.ChatGuid, out var chatId))
        {
            _toolInteractions.CancelAll(chatId, reason);
            return;
        }

        _logger.LogWarning(
            "[GenerationSessionService] ChatGuid '{ChatGuid}' is not a valid Guid; pending tool interactions were not cancelled.",
            session.ChatGuid);
    }

    // ---- 启动生成 ----
    /// <summary>
    /// 启动普通生成。会话持有 Chat/Agent 引用，消息操作直接作用在 Chat.Messages 上。
    /// overrides 非空时用其树 JSON 替代 Agent 的管线树（生成提供器场景）。
    /// externalCt 非空时与会话取消令牌链接：外部令牌取消（如提供器停止）会同时取消本次生成。
    /// </summary>
    public void StartGeneration(GenerationSession session, Agent agent, Chat chat,
        bool throwExceptionInsteadOfPopup = false, PipelineTreeOverrides? overrides = null,
        CancellationToken externalCt = default, GenerationInvocation? invocation = null,
        Message? targetMessage = null)
    {
        if (session.IsActive)
        {
            _logger.LogWarning("[GenerationSessionService] Session {ChatGuid} already active, ignoring duplicate start",
                session.ChatGuid);
            return;
        }

        session.Chat = chat;
        session.Agent = agent;
        session.IsActive = true;
        session.Phase = "pre";
        var lease = chat.ClaimWriteLease();
        var run = session.BeginRun(externalCt, lease);
        run.GeneratingMessageId = targetMessage?.Id ?? Guid.Empty;
        session.NotifyStateChanged();

        var effectiveInvocation = invocation ?? GenerationInvocation.ForUser(chat, agent);
        var running = Task.Run(() =>
            RunGenerationLoop(session, run, agent, chat, continuationMessage: null,
                throwExceptionInsteadOfPopup, overrides, effectiveInvocation));
        run.RunningTask = running;
        session.RunningTask = running;
    }

    /// <summary>
    /// 启动续写生成。
    /// </summary>
    public void StartContinuation(GenerationSession session, Agent agent, Chat chat,
        Message continuationMessage, bool throwExceptionInsteadOfPopup = false)
    {
        if (session.IsActive)
        {
            _logger.LogWarning("[GenerationSessionService] Session {ChatGuid} already active, ignoring duplicate start",
                session.ChatGuid);
            return;
        }

        session.Chat = chat;
        session.Agent = agent;
        session.IsActive = true;
        session.Phase = "pre";
        var lease = chat.ClaimWriteLease();
        var run = session.BeginRun(CancellationToken.None, lease);
        run.GeneratingMessageId = Guid.Empty;
        session.NotifyStateChanged();

        var invocation = GenerationInvocation.ForUser(chat, agent);
        var running = Task.Run(() =>
            RunGenerationLoop(session, run, agent, chat, continuationMessage,
                throwExceptionInsteadOfPopup, overrides: null, invocation));
        run.RunningTask = running;
        session.RunningTask = running;
    }

    // ---- 生成主循环 ----

    private async Task RunGenerationLoop(
        GenerationSession session,
        GenerationSession.GenerationRun run,
        Agent agent,
        Chat chat,
        Message? continuationMessage,
        bool throwExceptionInsteadOfPopup,
        PipelineTreeOverrides? overrides,
        GenerationInvocation invocation)
    {
        using var writeScope = ChatWriteCoordinator.Enter(run.WriteLease);
        var ct = run.Token;
        string? originalContent = continuationMessage?.Content;

        // 每次开始新一轮生成都重新从持久化读取 Agent，避免长期驻留的对话页
        // 持有过期副本，导致在其它连接中编辑的节点树 / 后处理树不生效。
        agent = ReloadAgent(agent);
        if (session.IsRunCurrent(run))
            session.Agent = agent;

        try
        {
            await _generationManager.GenerateStreamAsync(
                agent, chat,
                onStreamDelta: accumulated =>
                {
                    if (!session.IsRunCurrent(run)) return Task.CompletedTask;
                    session.Phase = "gen";
                    HandleStreamDelta(session, run, chat, accumulated);
                    return Task.CompletedTask;
                },
                onAssistantComplete: accumulated =>
                {
                    if (!session.IsRunCurrent(run)) return Task.CompletedTask;
                    session.Phase = null;
                    HandleAssistantComplete(session, run, chat, accumulated, originalContent, continuationMessage);
                    GetDirty(chat, agent);
                    session.NotifyStateChanged();
                    return Task.CompletedTask;
                },
                onMessagesCommitted: appended =>
                {
                    if (!session.IsRunCurrent(run)) return Task.CompletedTask;
                    HandleCommittedMessages(session, chat, appended);
                    return Task.CompletedTask;
                },
                onPostGenerationStarted: () =>
                {
                    if (!session.IsRunCurrent(run)) return Task.CompletedTask;
                    session.Phase = "post";
                    var msg = run.GeneratingMessageId != Guid.Empty
                        ? chat.FindMessage(run.GeneratingMessageId)
                        : chat.Messages.FirstOrDefault(
                            m => m.GenerationState == MessageGenerationState.Generating);
                    if (msg != null)
                        msg.GenerationState = MessageGenerationState.PostProcessing;
                    session.NotifyStateChanged();
                    return Task.CompletedTask;
                },
                invocation: invocation,
                overrides: overrides,
                cancellationToken: ct);
        }
        catch (OperationCanceledException)
        {
            if (session.IsRunCurrent(run))
            {
                session.Phase = null;

                // 取消同样要收尾本轮消息状态：停在本轮的 Generating / PostProcessing 会让
                // 气泡一直显示"生成中"（状态随消息持久化），直到用户重开对话才被修复。
                FinalizeInterruptedMessages(chat, "generation_cancelled");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex.StackTrace);

            if (!session.IsRunCurrent(run))
            {
                // 旧任务的异常属于已被取代的那次运行，不能弹到当前生成上，也不能收尾当前消息。
                _logger.LogWarning(
                    "[GenerationSessionService] Stale generation for chat {ChatGuid} ended with error after " +
                    "a newer generation took over: {Message}", chat.Guid, ex.Message);
                return;
            }

            session.Phase = null;
            FinalizeInterruptedMessages(chat, "generation_failed");

            if (throwExceptionInsteadOfPopup)
                throw;

            session.NotifyError(
                $"{ex.Message} \n {ex.InnerException?.Message ?? ""}",
                _loc.Format("chat.gen_error", ex.Source ?? "[NULL]"));
        }
        finally
        {
            bool wasCurrent = session.EndRun(run);
            if (wasCurrent)
            {
                // 安全网：生成结束时不应残留待回答交互（异常、取消、正常结束都走这里）。
                _toolInteractions.CancelAll(chat.Guid, "generation_finished");

                session.IsActive = false;
                session.Phase = null;
                try
                {
                    GetDirty(chat, agent);
                }
                catch (ChatWriteConflictException ex)
                {
                    // 收尾期间如果别的运行已经接管并推进了写代际，旧收尾不能再覆盖它。
                    _logger.LogWarning(ex,
                        "[GenerationSessionService] Skipped stale chat metadata save for chat {ChatGuid}.",
                        chat.Guid);
                }

                session.NotifyStateChanged();
                session.NotifyGenerationCompleted();
            }
        }
    }

    /// <summary>
    /// 把本轮遗留的 Generating / Regenerating / PostProcessing 消息收尾为 Completed 并落库。
    /// 取消与异常都必须走到这里：GenerationState 随消息持久化，残留状态会让气泡一直显示"生成中"，
    /// 直到用户重开对话才被 <c>HealInterruptedMessageStates</c> 修复。重复调用是幂等的。
    /// </summary>
    private void FinalizeInterruptedMessages(Chat chat, string reason)
    {
        var stale = chat.AllMessages.Where(m => m.IsGenerating).ToList();
        if (stale.Count == 0) return;

        foreach (var msg in stale)
        {
            msg.GenerationState = MessageGenerationState.Completed;

            // 收尾落库失败不能反过来吞掉/替换取消异常（会让一次"停止"变成错误弹窗），
            // 但必须记录：内存里已 Completed，存储里可能仍是 Generating。
            try
            {
                chat.SaveMessage(_messageStore, msg);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[GenerationSessionService] 收尾消息 {MessageId} 落库失败（{Reason}）。", msg.Id, reason);
            }
        }

        _logger.LogInformation(
            "[GenerationSessionService] 已收尾 {Count} 条未完成消息（{Reason}）。", stale.Count, reason);
    }

    private Agent ReloadAgent(Agent agent)
    {
        try
        {
            return Agent.Load(agent.Guid, _kvData);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[GenerationSessionService] Failed to reload agent {AgentGuid}, using in-memory copy: {Message}",
                agent.Guid, ex.Message);
            return agent;
        }
    }

    // ---- 回调处理 ----

    private void HandleStreamDelta(GenerationSession session, GenerationSession.GenerationRun run, Chat chat,
        ResponseEx accumulated)
    {
        var target = run.GeneratingMessageId != Guid.Empty
            ? chat.FindMessage(run.GeneratingMessageId)
            : null;
        var regenerating = target is { GenerationState: MessageGenerationState.Regenerating }
            ? target
            : chat.Messages.FirstOrDefault(
                m => m.GenerationState == MessageGenerationState.Regenerating);
        Message genMsg;

        if (regenerating != null)
        {
            genMsg = regenerating;
            genMsg.Content = "";
            genMsg.Thinking = null;
            genMsg.ToolCalls = null;
            genMsg.GenerationMetadata = null;
            genMsg.GenerationState = MessageGenerationState.Generating;
            chat.SaveMessage(_messageStore, genMsg);
        }
        else
        {
            var existingGen = target is { GenerationState: MessageGenerationState.Generating }
                ? target
                : chat.Messages.FirstOrDefault(
                    m => m.GenerationState == MessageGenerationState.Generating);
            if (existingGen != null)
            {
                genMsg = existingGen;
            }
            else
            {
                genMsg = new Message
                {
                    Content = "",
                    Thinking = string.Empty,
                    timestamp = DateTime.Now,
                    sender = Sender.AI,
                    GenerationState = MessageGenerationState.Generating
                };
                chat.AddMessage(genMsg);
                chat.SaveMessage(_messageStore, genMsg);
            }
        }

        run.GeneratingMessageId = genMsg.Id;

        // 记录增量到达前的状态：据此判断本次增量实际更新了哪个生成目标（thinking / 正文 / 工具调用）。
        var previousContent = genMsg.Content ?? string.Empty;
        var previousThinking = genMsg.Thinking;
        var previousToolCalls = genMsg.ToolCalls;

        // 更新消息内容（流式增量）
        if (!string.IsNullOrEmpty(accumulated.Body.Content))
        {
            genMsg.Content = accumulated.Body.Content;
        }

        if (accumulated.Body.thinking != null)
            genMsg.Thinking = accumulated.Body.thinking;

        if (accumulated.Body.toolCalls != null)
        {
            // 复制工具调用快照：流式累积器会原地修改自己的 ToolCall 列表，
            // 若直接共享引用，下一次增量比较时就无法发现参数变化。
            genMsg.ToolCalls = CloneToolCalls(accumulated.Body.toolCalls);
        }

        genMsg.GenerationMetadata = accumulated.Body.GenerationMetadata;

        var generationTarget = ResolveGenerationTarget(
            previousContent, previousThinking, previousToolCalls, accumulated.Body);
        if (generationTarget != MessageGenerationTarget.None)
            genMsg.GenerationTarget = generationTarget;

        session.NotifyScrollRequested();
        session.NotifyStateChanged();
    }

    /// <summary>
    /// 根据本次累积响应相对上一次状态的变化判断当前生成目标。
    /// 同一个增量里多个区域同时变化时，按「工具调用 &gt; 正文 &gt; 思维链」取最需要展示的目标。
    /// </summary>
    private static MessageGenerationTarget ResolveGenerationTarget(
        string previousContent,
        string? previousThinking,
        List<ToolCall>? previousToolCalls,
        ChatMessage current)
    {
        if (!ToolCallsEqual(previousToolCalls, current.toolCalls))
            return MessageGenerationTarget.ToolCall;

        if (!string.Equals(previousContent, current.Content ?? string.Empty, StringComparison.Ordinal))
            return MessageGenerationTarget.Content;

        // 部分流式解析器会把「没有思考」表示为空串，与 null 一样不算已出现思考内容。
        if (!string.Equals(NormalizeText(previousThinking), NormalizeText(current.thinking), StringComparison.Ordinal))
            return MessageGenerationTarget.Thinking;

        return MessageGenerationTarget.None;
    }

    private static string? NormalizeText(string? value)
        => string.IsNullOrEmpty(value) ? null : value;

    private static bool ToolCallsEqual(List<ToolCall>? left, List<ToolCall>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        // 流式响应即使没有工具调用也可能携带空列表，与 null 一样表示「没有调用」。
        if (left is not { Count: > 0 } && right is not { Count: > 0 }) return true;
        if (left == null || right == null) return false;
        if (left.Count != right.Count) return false;

        for (int i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a.index != b.index
                || !string.Equals(a.id, b.id, StringComparison.Ordinal)
                || !string.Equals(a.name, b.name, StringComparison.Ordinal)
                || !string.Equals(a.arguments, b.arguments, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static List<ToolCall>? CloneToolCalls(List<ToolCall>? calls)
        => calls?.Select(call => new ToolCall
        {
            name = call.name,
            id = call.id,
            arguments = call.arguments,
            index = call.index
        }).ToList();

    private void HandleAssistantComplete(GenerationSession session, GenerationSession.GenerationRun run,
        Chat chat, ResponseEx accumulated,
        string? originalContent, Message? continuationMessage)
    {
        var genMsg = chat.FindMessage(run.GeneratingMessageId);
        if (genMsg == null)
        {
            // 后处理节点可能删掉了本轮消息（例如判定该轮无效并替换为自定义消息）。
            // 消息已经不在 Chat 里，这里不再回写，也不试图重建。
            if (run.GeneratingMessageId != Guid.Empty)
                _logger.LogInformation(
                    "[GenerationSessionService] Round message {MessageId} was removed by the post-generation pipeline; skipping write-back",
                    run.GeneratingMessageId);
            run.GeneratingMessageId = Guid.Empty;
            return;
        }

        if (continuationMessage != null)
        {
            // 续写模式：保留原始前缀
            genMsg.Content = (originalContent ?? "") + accumulated.Body.Content;
        }
        else
        {
            genMsg.Content = accumulated.Body.Content;
        }

        genMsg.GenerationMetadata = accumulated.Body.GenerationMetadata;

        genMsg.GenerationState = MessageGenerationState.Completed;
        if (continuationMessage != null)
            genMsg.IsContinuation = false;
        chat.SaveMessage(_messageStore, genMsg);

        session.NotifyAgentMessageCompleted(genMsg);
        run.GeneratingMessageId = Guid.Empty;
    }

    /// <summary>
    /// 后处理节点本轮追加的消息。节点已负责写库，这里只把它们同步给插件面板与界面。
    /// </summary>
    private void HandleCommittedMessages(GenerationSession session, Chat chat, IReadOnlyList<Message> appended)
    {
        foreach (var msg in appended)
        {
            if (msg.sender == Sender.ToolResult)
                session.NotifyToolResultAdded(msg);
            else if (msg.sender == Sender.AI)
                session.NotifyAgentMessageCompleted(msg);
        }

        session.NotifyScrollRequested();
        session.NotifyStateChanged();
    }

    private void GetDirty(Chat chat, Agent agent)
    {
        chat.LastModifyTime = DateTime.Now;
        chat.Save(_kvData);

        // 提供器生成的 Chat 不在 Agent.ChatGuids 中（记录在事件的 GeneratedChatGuids），
        // MoveChatToTop 对它是无操作，无需因此整写 Agent
        if (chat.ProviderSource != null)
            return;

        // 只更新 ChatGuids 顺序，避免整对象 Save 覆盖其它连接（如 Agent 编辑器）的并发编辑。
        try
        {
            Agent.Update(agent.Guid, _kvData, a => a.MoveChatToTop(chat.Guid));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[GenerationSessionService] Failed to persist chat order for agent {AgentGuid}: {Message}",
                agent.Guid, ex.Message);
        }
    }
}
