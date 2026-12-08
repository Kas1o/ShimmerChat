using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Singletons
{
    /// <summary>
    /// 生成提供器宿主服务。
    ///
    /// 职责：
    /// 1. 启动时扫描所有 Agent 的生成事件，实例化并启动对应提供器；
    /// 2. 提供 <see cref="IProviderTriggerService"/>：创建 Chat、按顺序写入提供器
    ///    给出的初始消息、以事件的管线树覆盖执行一次完整生成（复用
    ///    GenerationSessionService）；
    /// 3. 维护事件运行状态（LastTriggerTime / LastRunStatus），错误落盘 DebugOutput。
    ///
    /// 注册为 Singleton + IHostedService。
    /// </summary>
    public class GenerationProviderHostService : IHostedService, IProviderTriggerService
    {
        /// <summary>每个事件最多保留的生成 Chat 记录数</summary>
        private const int MaxGeneratedChats = 100;

        private readonly IGenerationProviderRegistry _registry;
        private readonly IGenerationEventStore _eventStore;
        private readonly IKVDataService _kvData;
        private readonly IMessageStoreService _messageStore;
        private readonly GenerationSessionService _sessionService;
        private readonly IDebugOutputService _debugOutput;
        private readonly ILocService _loc;
        private readonly ILogger<GenerationProviderHostService> _logger;

        /// <summary>运行中的提供器实例，键为 "{agentGuid}:{eventId}"</summary>
        private readonly ConcurrentDictionary<string, IGenerationProvider> _running = new();

        /// <summary>事件生命周期操作互斥锁：防止启动扫描与 UI 操作并发触发
        /// 同一事件的 Stop→Start 时产生双实例泄漏（两个 CRON 循环同时运行）</summary>
        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

        public GenerationProviderHostService(
            IGenerationProviderRegistry registry,
            IGenerationEventStore eventStore,
            IKVDataService kvData,
            IMessageStoreService messageStore,
            GenerationSessionService sessionService,
            IDebugOutputService debugOutput,
            ILocService loc,
            ILogger<GenerationProviderHostService> logger)
        {
            _registry = registry;
            _eventStore = eventStore;
            _kvData = kvData;
            _messageStore = messageStore;
            _sessionService = sessionService;
            _debugOutput = debugOutput;
            _loc = loc;
            _logger = logger;
        }

        private static string MakeKey(Guid agentGuid, string eventId) => $"{agentGuid}:{eventId}";

        // ─── IHostedService ───

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // 后台加载，避免阻塞应用启动（提供器 StartAsync 可能做网络监听等操作）
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var guid in Agent.GetAllAgentGuids(_kvData))
                    {
                        await ReloadAgentAsync(guid);
                    }
                    _logger.LogInformation(
                        "[GenerationProviderHost] Startup complete. Running providers: {Count}", _running.Count);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[GenerationProviderHost] Startup error: {Message}", ex.Message);
                }
            });
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            foreach (var key in _running.Keys.ToList())
            {
                if (_running.TryRemove(key, out var provider))
                {
                    try { await provider.StopAsync(); }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "[GenerationProviderHost] Stop provider {Key} error: {Message}",
                            key, ex.Message);
                    }
                }
            }
        }

        // ─── 事件生命周期管理（供 UI 调用） ───

        /// <summary>指定事件是否有提供器实例正在运行</summary>
        public bool IsEventRunning(Guid agentGuid, string eventId)
            => _running.ContainsKey(MakeKey(agentGuid, eventId));

        /// <summary>
        /// 重新加载单个事件：停止旧实例，若事件存在且启用则重新启动。
        /// 事件配置修改后由 UI 调用。
        /// </summary>
        public async Task ReloadEventAsync(Guid agentGuid, string eventId)
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                await StopEventCoreAsync(agentGuid, eventId);
                var evt = _eventStore.GetEvent(agentGuid, eventId);
                if (evt != null && evt.Enabled)
                    await StartEventCoreAsync(agentGuid, evt);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        /// <summary>
        /// 重新加载指定 Agent 的全部事件（停止旧的、启动启用的）。
        /// </summary>
        public async Task ReloadAgentAsync(Guid agentGuid)
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                var prefix = agentGuid.ToString() + ":";
                foreach (var key in _running.Keys.Where(k => k.StartsWith(prefix)).ToList())
                {
                    await StopEventCoreAsync(agentGuid, key[prefix.Length..]);
                }

                foreach (var evt in _eventStore.GetEvents(agentGuid))
                {
                    if (evt.Enabled)
                        await StartEventCoreAsync(agentGuid, evt);
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        /// <summary>停止指定事件的提供器实例（事件删除/禁用时由 UI 调用）</summary>
        public async Task StopEventAsync(Guid agentGuid, string eventId)
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                await StopEventCoreAsync(agentGuid, eventId);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task StopEventCoreAsync(Guid agentGuid, string eventId)
        {
            if (_running.TryRemove(MakeKey(agentGuid, eventId), out var provider))
            {
                try
                {
                    await provider.StopAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "[GenerationProviderHost] Stop provider error (Agent {AgentGuid}, Event {EventId}): {Message}",
                        agentGuid, eventId, ex.Message);
                }
            }
        }

        private async Task StartEventCoreAsync(Guid agentGuid, GenerationEvent evt)
        {
            // 防御：生命周期锁内正常不会重复启动，但防止未来调用路径遗漏
            if (_running.ContainsKey(MakeKey(agentGuid, evt.Id)))
            {
                _logger.LogWarning(
                    "[GenerationProviderHost] Provider already running (Agent {AgentGuid}, Event {EventId}), skip start",
                    agentGuid, evt.Id);
                return;
            }

            var typeInfo = _registry.GetProviderType(evt.ProviderTypeName);
            if (typeInfo == null)
            {
                _eventStore.UpdateEventStatus(agentGuid, evt.Id, null, "PROVIDER_MISSING");
                _logger.LogWarning(
                    "[GenerationProviderHost] Provider type '{TypeName}' not found (plugin missing?). Agent {AgentGuid}, Event {EventId}",
                    evt.ProviderTypeName, agentGuid, evt.Id);
                return;
            }

            var instance = _registry.CreateInstance(typeInfo);
            if (instance == null)
                return;

            if (!string.IsNullOrEmpty(evt.ConfigJson))
            {
                try
                {
                    ProviderConfigHelper.Populate(instance, evt.ConfigJson);
                }
                catch (Exception ex)
                {
                    _eventStore.UpdateEventStatus(agentGuid, evt.Id, null, $"CONFIG_ERROR: {ex.Message}");
                    _logger.LogError(ex,
                        "[GenerationProviderHost] Config deserialization failed (Agent {AgentGuid}, Event {EventId}): {Message}",
                        agentGuid, evt.Id, ex.Message);
                    return;
                }
            }

            var runtime = new ProviderRuntimeContext
            {
                AgentGuid = agentGuid,
                Event = evt,
                TriggerService = this,
                DebugOutput = _debugOutput,
                KVData = _kvData,
                LocService = _loc
            };

            try
            {
                await instance.StartAsync(runtime);
                _running[MakeKey(agentGuid, evt.Id)] = instance;
            }
            catch (Exception ex)
            {
                _eventStore.UpdateEventStatus(agentGuid, evt.Id, null, $"START_ERROR: {ex.Message}");
                _debugOutput.Write("GenerationProvider", "error",
                    $"[{agentGuid}/{evt.Id}] Provider start failed: {ex.Message}");
                _logger.LogError(ex,
                    "[GenerationProviderHost] Provider start failed (Agent {AgentGuid}, Event {EventId}): {Message}",
                    agentGuid, evt.Id, ex.Message);
            }
        }

        // ─── IProviderTriggerService ───

        /// <summary>
        /// UI「立即触发」：要求提供器实现 <see cref="IManualTriggerProvider"/>，
        /// 由提供器构造初始消息后走正常触发流程。
        /// 未实现该能力时显式失败，不做"无消息也要生成"的静默兜底。
        /// </summary>
        public async Task<Guid> TriggerManualAsync(Guid agentGuid, string eventId,
            CancellationToken ct = default)
        {
            var evt = GetEventOrThrow(agentGuid, eventId);
            var sourceProvider = ResolveProviderInstance(agentGuid, eventId, evt);

            if (sourceProvider is not IManualTriggerProvider manual)
            {
                throw new InvalidOperationException(
                    $"Provider type '{evt.ProviderTypeName}' does not support manual trigger " +
                    $"(event '{eventId}' on agent '{agentGuid}').");
            }

            var messages = manual.CreateManualTriggerMessages()
                ?? throw new InvalidOperationException(
                    $"Provider type '{evt.ProviderTypeName}' returned null from " +
                    $"{nameof(IManualTriggerProvider.CreateManualTriggerMessages)} " +
                    $"(event '{eventId}' on agent '{agentGuid}').");

            return await TriggerCoreAsync(agentGuid, evt, sourceProvider,
                messages, overrides: null, ct);
        }

        /// <summary>
        /// 提供器类型是否支持 UI「立即触发」。UI 用它显式禁用入口，
        /// 而不是等到点击后才在后台日志里报错。
        /// </summary>
        public bool SupportsManualTrigger(string providerTypeName)
        {
            var typeInfo = _registry.GetProviderType(providerTypeName);
            return typeInfo != null && typeof(IManualTriggerProvider).IsAssignableFrom(typeInfo.Type);
        }

        /// <summary>
        /// 触发一次生成：创建 Chat（带来源标记与 Render 树盖印）→ 按顺序写入
        /// 提供器给的初始消息 → 以提供器声明的树覆盖执行生成 → 回写事件状态。
        /// </summary>
        public async Task<Guid> TriggerAsync(Guid agentGuid, string eventId,
            IReadOnlyList<Message> initialMessages,
            PipelineTreeOverrides? overrides = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(initialMessages);

            var evt = GetEventOrThrow(agentGuid, eventId);
            // 管线覆盖的来源实例：优先运行中的提供器，否则临时实例化并填充配置
            // （事件禁用时手动触发也能使用正确配置）
            var sourceProvider = ResolveProviderInstance(agentGuid, eventId, evt);

            return await TriggerCoreAsync(agentGuid, evt, sourceProvider,
                initialMessages, overrides, ct);
        }

        private GenerationEvent GetEventOrThrow(Guid agentGuid, string eventId)
            => _eventStore.GetEvent(agentGuid, eventId)
                ?? throw new InvalidOperationException(
                    $"Generation event '{eventId}' not found for agent '{agentGuid}'.");

        private IGenerationProvider ResolveProviderInstance(Guid agentGuid, string eventId,
            GenerationEvent evt)
        {
            if (_running.TryGetValue(MakeKey(agentGuid, eventId), out var runningProvider))
                return runningProvider;

            var typeInfo = _registry.GetProviderType(evt.ProviderTypeName)
                ?? throw new InvalidOperationException(
                    $"Provider type '{evt.ProviderTypeName}' not found for event '{eventId}' (plugin missing?).");
            var instance = _registry.CreateInstance(typeInfo)
                ?? throw new InvalidOperationException(
                    $"Failed to create provider instance of '{evt.ProviderTypeName}'.");
            ProviderConfigHelper.Populate(instance, evt.ConfigJson);
            return instance;
        }

        private async Task<Guid> TriggerCoreAsync(Guid agentGuid, GenerationEvent evt,
            IGenerationProvider sourceProvider, IReadOnlyList<Message> initialMessages,
            PipelineTreeOverrides? overrides, CancellationToken ct)
        {
            overrides ??= sourceProvider.GetPipelineOverrides();

            var agent = Agent.Load(agentGuid, _kvData);

            var chat = new Chat
            {
                Guid = Guid.NewGuid(),
                Name = $"{evt.Name} {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                CreateTime = DateTime.Now,
                LastModifyTime = DateTime.Now,
                ProviderSource = evt.ProviderTypeName,
                SourceEventId = evt.Id,
                // Render 覆盖随 Chat 盖印，渲染阶段直接读取，不受事件配置后续修改影响
                SourceRenderModifierTreeJson = overrides?.RenderModifierTreeJson
            };

            foreach (var message in initialMessages)
            {
                // Order 是 Chat 的排序契约，只由宿主分配；不信任提供器传入的值
                message.Order = -1;
                chat.AddMessage(message);
                chat.SaveMessage(_messageStore, message);
            }

            chat.Save(_kvData);

            // 回写事件状态与生成的 Chat 记录
            evt.LastTriggerTime = DateTime.Now;
            if (!evt.GeneratedChatGuids.Contains(chat.Guid))
                evt.GeneratedChatGuids.Insert(0, chat.Guid);
            if (evt.GeneratedChatGuids.Count > MaxGeneratedChats)
                evt.GeneratedChatGuids.RemoveRange(MaxGeneratedChats,
                    evt.GeneratedChatGuids.Count - MaxGeneratedChats);
            _eventStore.UpdateEvent(agentGuid, evt);

            var chatGuidStr = chat.Guid.ToString();
            var session = _sessionService.GetOrCreateSession(chatGuidStr, agent.Guid.ToString());
            var invocation = GenerationInvocation.ForProvider(
                chat, agent, evt.Id, evt.Name,
                sourceProvider as IEnvironmentCapabilityContributor);

            _sessionService.StartGeneration(session, agent, chat,
                throwExceptionInsteadOfPopup: true, overrides: overrides, externalCt: ct,
                invocation: invocation);

            var running = session.RunningTask;
            if (running != null)
            {
                string status;
                try
                {
                    await running;
                    status = "OK";
                }
                catch (OperationCanceledException)
                {
                    status = "CANCELLED";
                }
                catch (Exception ex)
                {
                    status = $"ERROR: {ex.Message}";
                    _debugOutput.Write("GenerationProvider", "error",
                        $"[{agentGuid}/{evt.Id}] Generation failed: {ex}");
                    _logger.LogError(ex,
                        "[GenerationProviderHost] Trigger generation failed (Agent {AgentGuid}, Event {EventId})",
                        agentGuid, evt.Id);
                }
                // 只回写状态字段：用生成开始时的旧快照整体覆盖会丢失
                // 生成期间用户对事件配置的并发修改
                _eventStore.UpdateEventStatus(agentGuid, evt.Id, null, status);
            }

            _sessionService.CleanupSession(chatGuidStr);
            return chat.Guid;
        }
    }
}
