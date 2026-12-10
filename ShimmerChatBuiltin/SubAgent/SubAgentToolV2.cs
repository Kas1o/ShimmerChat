using System.Collections.ObjectModel;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.FunctionCalling;
using SharperLLM.Util;
using ShimmerChatBuiltin.SubAgent.Sessions;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.SubAgent
{
    /// <summary>
    /// SubAgent 工具。内部维护 SubAgent 注册列表，GetDefinition 动态返回可用枚举。
    /// <para>
    /// 每次调用都会落成一条持久会话：结果以 JSON 信封返回（含 <c>session_id</c>），
    /// 调用方传回 <c>session_id</c> 即可继续同一会话。会话存在 KVData 空间 <c>SubAgent</c>，
    /// 不写入 Chats / 消息存储。
    /// </para>
    /// <para>
    /// 实现 <see cref="IToolV3"/>：本轮取消令牌贯穿子代理的修饰器树、后处理管线与轮次循环。
    /// 用户取消时抛 <see cref="OperationCanceledException"/>（会话状态记为 cancelled 后原样上抛），
    /// 不把取消伪装成 <c>ok:false</c> 的工具结果——否则父级会以为子代理"正常失败"并继续循环。
    /// </para>
    /// </summary>
    public class SubAgentToolV2 : IToolV3
    {
        /// <summary>工具返回信封里的错误码。面向 LLM，使用英文短标识。</summary>
        public static class ErrorCodes
        {
            public const string InvalidArguments = "INVALID_ARGUMENTS";
            public const string SubagentRequired = "SUBAGENT_REQUIRED";
            public const string SubagentNotRegistered = "SUBAGENT_NOT_REGISTERED";
            public const string TreeNotFound = "TREE_NOT_FOUND";
            public const string InvalidSessionId = "INVALID_SESSION_ID";
            public const string SessionNotFound = "SESSION_NOT_FOUND";
            public const string SessionOwnerMismatch = "SESSION_OWNER_MISMATCH";
            public const string SessionStoreError = "SESSION_STORE_ERROR";
            public const string NoApi = "NO_API";
            public const string TreeFailed = "TREE_FAILED";
            public const string LoopFailed = "LOOP_FAILED";
            public const string CapabilityUnavailable = "CAPABILITY_UNAVAILABLE";
            public const string SessionWaitingForInput = "SESSION_WAITING_FOR_INPUT";

            /// <summary>调用被用户 / 宿主取消（会话状态留痕用，不作为工具结果返回）。</summary>
            public const string Cancelled = "CANCELLED";
        }

        private readonly IKVDataService _kvData;
        private readonly IToolRegistry _toolRegistry;
        private readonly Guid _chatGuid;
        private readonly Guid _agentGuid;
        private readonly IPreGenerationNodeSerializer _serializer;
        private readonly ILocService _locService;
        private readonly IDebugOutputService _debugOutput;
        private readonly IPostGenerationManagerService? _postGenerationManager;
        private readonly IServiceProvider? _services;
        private readonly GenerationContext _parentContext;

        private readonly List<SubAgentEntry> _entries = new();

        /// <summary>父级 Chat Guid（<c>SharedChatGuid = true</c> 时使用）。</summary>
        public Guid ParentChatGuid => _chatGuid;

        /// <summary>父级 Agent Guid（<c>SharedAgentGuid = true</c> 时使用）。</summary>
        public Guid ParentAgentGuid => _agentGuid;

        public SubAgentToolV2(IKVDataService kvData,
            IToolRegistry toolRegistry, Guid chatGuid, Guid agentGuid,
            IPreGenerationNodeSerializer serializer, ILocService locService,
            IDebugOutputService debugOutput,
            IPostGenerationManagerService? postGenerationManager = null,
            IServiceProvider? services = null,
            GenerationContext? parentContext = null)
        {
            _kvData = kvData;
            _toolRegistry = toolRegistry;
            _chatGuid = chatGuid;
            _agentGuid = agentGuid;
            _serializer = serializer;
            _locService = locService;
            _debugOutput = debugOutput;
            _postGenerationManager = postGenerationManager;
            _services = services;
            _parentContext = parentContext ?? GenerationContext.CreateEmpty();
        }

        /// <summary>注册一个 SubAgent 配置（使用继承父级身份的默认选项）。</summary>
        public void AddSubAgent(SubAgentConfig config) => AddSubAgent(config, SubAgentToolOptions.InheritParent);

        /// <summary>
        /// 注册一个 SubAgent 配置。选项按配置项携带：同一轮生成里多个 SubAgentToolNode
        /// 共享本工具实例，开关不能挂在工具级别。
        /// </summary>
        public void AddSubAgent(SubAgentConfig config, SubAgentToolOptions options)
        {
            var guidStr = config.Guid.ToString();
            if (!_entries.Any(e => e.ConfigGuid == guidStr))
            {
                _entries.Add(new SubAgentEntry
                {
                    ConfigGuid = guidStr,
                    ConfigName = config.Name,
                    Config = config,
                    Options = options
                });
            }
        }

        public Tool GetDefinition()
        {
            var names = _entries.Select(e => e.ConfigName).ToList();
            return new Tool
            {
                name = "subagent_call",
                description = names.Count > 0
                    ? "Invoke a registered sub-agent. The result is a JSON envelope containing "
                      + "'session_id' and 'output' (plus 'thinking' when that sub-agent is configured to return it); "
                      + "to continue the same conversation (keeping its history), pass that 'session_id' back. "
                      + "Omit 'session_id' to start a new session. "
                      + "If the result has status='waiting_for_input', the sub-agent is suspended: call "
                      + "subagent_resume with the same session_id, interaction_id and an answer (or ask_user first). "
                      + $"Available sub-agents: {string.Join(", ", names)}"
                    : "Invoke a registered sub-agent. (None registered yet.)",
                parameters =
                [
                    (new ToolParameter
                    {
                        name = "subagent",
                        type = ParameterType.String,
                        description = $"Name of the sub-agent to invoke. Available: {string.Join(", ", names)}",
                        @enum = names
                    }, true),
                    (new ToolParameter
                    {
                        name = "task",
                        type = ParameterType.String,
                        description = "The task description for the sub-agent."
                    }, true),
                    (new ToolParameter
                    {
                        name = "session_id",
                        type = ParameterType.String,
                        description = "Optional. 'session_id' returned by a previous call; pass it to continue that session. "
                                      + "Omit to start a new session."
                    }, false),
                    (new ToolParameter
                    {
                        name = "title",
                        type = ParameterType.String,
                        description = "Optional. Title for a new session; ignored when continuing an existing session."
                    }, false)
                ]
            };
        }

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            // 开始前就取消：不要创建/打开会话，避免留下一条永远 running 的空记录。
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<SubAgentCallArgs>(out var args, out var argumentError) || args == null)
            {
                return OkEnvelope(ErrorEnvelope(null, null, ErrorCodes.InvalidArguments,
                    argumentError ?? "Invalid arguments."));
            }

            return await RunCoreAsync(args, ct);
        }

        private async Task<ToolResult> RunCoreAsync(SubAgentCallArgs args, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(args.subagent))
                return OkEnvelope(ErrorEnvelope(null, null, ErrorCodes.SubagentRequired, "subagent is required."));

            var entry = _entries.FirstOrDefault(e => e.ConfigName == args.subagent);
            if (entry == null)
                return OkEnvelope(ErrorEnvelope(null, args.subagent, ErrorCodes.SubagentNotRegistered,
                    $"SubAgent '{args.subagent}' is not registered. " +
                    $"Available: {string.Join(", ", _entries.Select(e => e.ConfigName))}"));

            var config = entry.Config;

            // 对齐 SubAgentNode：树解析失败时返回错误而非静默降级
            var rootNode = ResolveTree(config, _kvData);
            if (rootNode == null)
                return OkEnvelope(ErrorEnvelope(null, config.Name, ErrorCodes.TreeNotFound,
                    $"Tree for '{config.Name}' not found. Check config or shared preset."));

            var task = string.IsNullOrWhiteSpace(args.task) ? "Execute the configured task." : args.task!;
            var sessionIdArg = !string.IsNullOrWhiteSpace(args.session_id) ? args.session_id : args.chat_id;

            SubAgentSessionRunScope scope;
            if (!string.IsNullOrWhiteSpace(sessionIdArg))
            {
                if (!Guid.TryParse(sessionIdArg, out var sessionId))
                    return OkEnvelope(ErrorEnvelope(null, config.Name, ErrorCodes.InvalidSessionId,
                        $"session_id '{sessionIdArg}' is not a valid GUID."));

                var opened = SubAgentSessionStore.Open(_kvData, _debugOutput, sessionId);
                if (opened.Status == SubAgentSessionLoadStatus.NotFound)
                    return OkEnvelope(ErrorEnvelope(sessionId, config.Name, ErrorCodes.SessionNotFound,
                        $"Session '{sessionId}' was not found. Omit session_id to start a new session."));
                if (opened.Scope == null)
                    return OkEnvelope(ErrorEnvelope(sessionId, config.Name, ErrorCodes.SessionStoreError,
                        $"Session '{sessionId}' could not be loaded: {opened.Error}"));

                scope = opened.Scope;
                if (scope.Session.ConfigGuid != config.Guid)
                {
                    var owner = $"'{scope.Session.ConfigName}' ({scope.Session.ConfigGuid})";
                    scope.Dispose();
                    return OkEnvelope(ErrorEnvelope(sessionId, config.Name, ErrorCodes.SessionOwnerMismatch,
                        $"Session '{sessionId}' belongs to sub-agent config {owner}, not " +
                        $"'{config.Name}' ({config.Guid}). Omit session_id to start a new session."));
                }

                if (scope.Session.Status == SubAgentSessionStatus.WaitingForInput)
                {
                    var waitingSessionId = scope.Session.Id;
                    var pending = scope.Session.PendingInteraction;
                    scope.Dispose();
                    return OkEnvelope(ErrorEnvelope(waitingSessionId, config.Name,
                        ErrorCodes.SessionWaitingForInput,
                        "This session is waiting for input. Call subagent_resume with " +
                        $"session_id='{waitingSessionId}', interaction_id='{pending?.InteractionId}', and an answer.",
                        null));
                }

                // 续聊：本次 task 作为新的用户消息追加到会话历史。
                // markRunning 必须为 true：旧会话上一次的状态是 Completed / Failed，
                // 不重置就会让索引一直显示旧状态，面板也不会把它算作进行中。
                scope.Append(SubAgentSessionMessages.FromPrompt(
                    new ChatMessage { Content = task }, PromptBuilder.From.user), markRunning: true);
            }
            else
            {
                var started = SubAgentSessionStore.StartNew(
                    _kvData, _debugOutput, config,
                    SubAgentSession.BuildTitle(args.title, task),
                    SubAgentSessionMessages.FromPrompt(new ChatMessage { Content = task }, PromptBuilder.From.user),
                    _chatGuid, _agentGuid,
                    options: entry.Options,
                    interactionPolicy: config.InteractionPolicy);

                if (started.Scope == null)
                    return OkEnvelope(ErrorEnvelope(null, config.Name, ErrorCodes.SessionStoreError,
                        $"Failed to create a session for '{config.Name}': {started.Error}"));

                scope = started.Scope;
            }

            using (scope)
            {
                // 运行登记必须早于任何可能耗时的步骤：面板的「运行监视」靠它判断
                // 「真的在跑」还是「索引里残留的 Running（无活动）」。
                using var activity = SubAgentActivityRegistry.Begin(scope.Session, _debugOutput);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // 会话创建时固化的策略/作用域优先，保证续聊与 resume 的语义一致。
                    return await RunAsync(scope, entry, rootNode, ct,
                        new SubAgentToolOptions
                        {
                            SharedChatGuid = scope.Session.SharedChatGuid,
                            SharedAgentGuid = scope.Session.SharedAgentGuid
                        },
                        scope.Session.InteractionPolicy, activity);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 取消是"本轮被中止"，不是工具结果：会话状态留痕后原样上抛，
                    // 让执行节点中止本轮，而不是写回一条 ok:false 的信封继续循环。
                    activity.Cancel();
                    scope.Fail(ErrorCodes.Cancelled, "The call was cancelled before it finished.");
                    throw;
                }
            }
        }

        /// <summary>
        /// 恢复一个 WaitingForInput 的子代理：把父 Agent 的答案写成 ask_user 的 tool_result，
        /// 清除 pending，重新进入子代理 loop。
        /// </summary>
        public async Task<ToolResult> ResumeAsync(
            string? sessionIdText, string? interactionIdText, JObject? answer,
            string? outcome, string? reason, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!Guid.TryParse(sessionIdText, out var sessionId))
                return OkEnvelope(ErrorEnvelope(null, null, ErrorCodes.InvalidSessionId,
                    $"session_id '{sessionIdText}' is not a valid GUID."));

            if (!Guid.TryParse(interactionIdText, out var interactionId))
                return OkEnvelope(ErrorEnvelope(sessionId, null, ErrorCodes.InvalidArguments,
                    $"interaction_id '{interactionIdText}' is not a valid GUID."));

            var opened = SubAgentSessionStore.Open(_kvData, _debugOutput, sessionId);
            if (opened.Status == SubAgentSessionLoadStatus.NotFound)
                return OkEnvelope(ErrorEnvelope(sessionId, null, ErrorCodes.SessionNotFound,
                    $"Session '{sessionId}' was not found."));
            if (opened.Scope == null)
                return OkEnvelope(ErrorEnvelope(sessionId, null, ErrorCodes.SessionStoreError,
                    $"Session '{sessionId}' could not be loaded: {opened.Error}"));

            using var scope = opened.Scope;
            var session = scope.Session;

            if (session.Status != SubAgentSessionStatus.WaitingForInput)
                return OkEnvelope(ErrorEnvelope(session.Id, session.ConfigName,
                    ErrorCodes.SessionWaitingForInput,
                    $"Session '{session.Id}' is not waiting for input (status: {StatusText(session.Status)})."));

            var pending = session.PendingInteraction;
            if (pending == null || pending.InteractionId != interactionId)
            {
                return OkEnvelope(ErrorEnvelope(session.Id, session.ConfigName,
                    ErrorCodes.InvalidArguments,
                    $"interaction_id '{interactionId}' does not match the pending interaction."));
            }

            if (session.ParentChatGuid is { } parentChat && parentChat != _chatGuid)
                return OkEnvelope(ErrorEnvelope(session.Id, session.ConfigName,
                    ErrorCodes.SessionOwnerMismatch,
                    "This session belongs to a different parent chat."));

            if (session.ParentAgentGuid is { } parentAgent && parentAgent != _agentGuid)
                return OkEnvelope(ErrorEnvelope(session.Id, session.ConfigName,
                    ErrorCodes.SessionOwnerMismatch,
                    "This session belongs to a different parent agent."));

            var config = _entries.FirstOrDefault(e => e.ConfigGuid == session.ConfigGuid.ToString())?.Config
                         ?? LoadConfig(_kvData, session.ConfigGuid.ToString());
            if (config == null)
                return OkEnvelope(ErrorEnvelope(session.Id, session.ConfigName,
                    ErrorCodes.SubagentNotRegistered,
                    $"Sub-agent config '{session.ConfigGuid}' is no longer available; cannot resume."));

            var rootNode = ResolveTree(config, _kvData);
            if (rootNode == null)
                return OkEnvelope(ErrorEnvelope(session.Id, config.Name, ErrorCodes.TreeNotFound,
                    $"Tree for '{config.Name}' not found. Check config or shared preset."));

            var (result, validationError) = BuildResumeResult(pending, answer, outcome, reason);
            if (validationError != null)
                return OkEnvelope(ErrorEnvelope(session.Id, config.Name,
                    ErrorCodes.InvalidArguments, validationError));

            var toolResultMessage = SubAgentSessionMessages.FromPrompt(
                new ChatMessage { Content = result!.ToModelJson(), id = pending.ToolCallId },
                PromptBuilder.From.tool_result);

            if (!scope.Append(toolResultMessage))
            {
                return OkEnvelope(ErrorEnvelope(session.Id, config.Name,
                    ErrorCodes.SessionStoreError,
                    "Failed to persist the resumed tool_result.", scope));
            }

            if (!scope.Resume())
            {
                return OkEnvelope(ErrorEnvelope(session.Id, config.Name,
                    ErrorCodes.SessionStoreError,
                    "Failed to clear the pending interaction.", scope));
            }

            var options = new SubAgentToolOptions
            {
                SharedChatGuid = session.SharedChatGuid,
                SharedAgentGuid = session.SharedAgentGuid
            };

            var entry = new SubAgentEntry
            {
                ConfigGuid = config.Guid.ToString(),
                ConfigName = config.Name,
                Config = config,
                Options = options
            };

            // 恢复路径的校验全部通过后才登记运行：前面的早退是「请求无效」，
            // 不是一次真正的子代理执行，不能让它出现在运行监视里。
            using var activity = SubAgentActivityRegistry.Begin(scope.Session, _debugOutput);
            try
            {
                return await RunAsync(scope, entry, rootNode, ct, options, session.InteractionPolicy, activity);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                activity.Cancel();
                scope.Fail(ErrorCodes.Cancelled, "The resume was cancelled before it finished.");
                throw;
            }
        }

        private static (ToolInteractionResult? Result, string? Error) BuildResumeResult(
            SubAgentPendingInteraction pending, JObject? answer, string? outcome, string? reason)
        {
            var normalizedOutcome = string.IsNullOrWhiteSpace(outcome) ? "answered" : outcome.Trim().ToLowerInvariant();

            if (pending.ExpiresAt is { } expiresAt && DateTime.Now > expiresAt)
                return (new ToolInteractionResult { Outcome = ToolInteractionOutcome.TimedOut }, null);

            if (normalizedOutcome == "skipped")
            {
                return (new ToolInteractionResult
                {
                    Outcome = ToolInteractionOutcome.Skipped,
                    Reason = string.IsNullOrWhiteSpace(reason) ? "parent_agent_skipped" : reason.Trim()
                }, null);
            }

            if (normalizedOutcome != "answered")
                return (null, $"Unknown outcome '{outcome}'. Expected 'answered' or 'skipped'.");

            if (answer == null)
                return (null, "An answered interaction requires an 'answer' JSON object.");

            var validationError = ValidateAnswer(pending, answer);
            if (validationError != null)
                return (null, validationError);

            return (new ToolInteractionResult
            {
                Outcome = ToolInteractionOutcome.Answered,
                Answer = answer
            }, null);
        }

        private static string? ValidateAnswer(SubAgentPendingInteraction pending, JObject answer)
        {
            foreach (var field in pending.Fields)
            {
                if (string.Equals(field.Kind, "Code", StringComparison.OrdinalIgnoreCase))
                    continue;

                var token = answer[field.Name];
                if (token == null || token.Type == JTokenType.Null)
                {
                    if (field.Required)
                        return $"Field '{field.Name}' is required.";
                    continue;
                }

                switch (field.Kind)
                {
                    case "Choice":
                        if (token.Type != JTokenType.String ||
                            field.Options == null ||
                            !field.Options.Contains(token.Value<string>() ?? "", StringComparer.Ordinal))
                        {
                            return $"Field '{field.Name}' must be one of: {string.Join(", ", field.Options ?? [])}.";
                        }
                        break;

                    case "MultiChoice":
                        if (token is not JArray array ||
                            array.Any(item => item.Type != JTokenType.String ||
                                field.Options == null ||
                                !field.Options.Contains(item.Value<string>() ?? "", StringComparer.Ordinal)))
                        {
                            return $"Field '{field.Name}' must be an array of allowed options.";
                        }
                        break;

                    case "Bool":
                        if (token.Type is not (JTokenType.Boolean or JTokenType.String))
                            return $"Field '{field.Name}' must be a boolean.";
                        break;

                    case "Code":
                        break;

                    default:
                        if (token.Type is not (JTokenType.String or JTokenType.Integer or JTokenType.Float or JTokenType.Boolean))
                            return $"Field '{field.Name}' must be a scalar value.";
                        break;
                }
            }

            return null;
        }

        private async Task<ToolResult> RunAsync(SubAgentSessionRunScope scope, SubAgentEntry entry,
            PreGenerationNodeWrapper rootNode, CancellationToken ct,
            SubAgentToolOptions? options = null, CapabilityPolicy? interactionPolicy = null,
            SubAgentActivityRun? activity = null)
        {
            var config = entry.Config;
            var session = scope.Session;
            var effectiveOptions = options ?? entry.Options;
            var policy = interactionPolicy ?? config.InteractionPolicy;

            activity?.Phase(SubAgentActivityPhase.Preparing);

            // 种子消息 = 会话历史（新建会话时只有本次 task；续聊时是旧历史 + 本次 task）
            var seedMessages = session.Messages.ToList();

            // SharedChatGuid / SharedAgentGuid 决定子代理树看到的作用域身份
            var chatGuid = effectiveOptions.SharedChatGuid ? _chatGuid : session.Id;
            var agentGuid = effectiveOptions.SharedAgentGuid ? _agentGuid : config.Guid;

            GenerationContext childContext;
            try
            {
                childContext = GenerationContextFactory.DeriveForSubAgent(
                    _parentContext,
                    new GenerationEnvironmentDescriptor(
                        GenerationOrigin.SubAgent, chatGuid, agentGuid,
                        SourceId: config.Guid.ToString(), DisplayName: config.Name),
                    policy,
                    config.Name);
            }
            catch (CapabilityUnavailableException ex)
            {
                return Fail(scope, config, ErrorCodes.CapabilityUnavailable,
                    $"[SubAgent Capability Error: {ex.Message}]", ex.Message, activity);
            }

            var persistent = new PersistentEnv
            {
                KVData = _kvData,
                ToolRegistry = _toolRegistry,
                Serializer = _serializer,
                LocService = _locService,
                DebugOutput = _debugOutput,
                PostGenerationManager = _postGenerationManager,
                Chat = new Chat { Name = session.Title, Guid = chatGuid },
                Agent = CreateVirtualAgent(agentGuid),
                Services = _services,
                Context = childContext
            };
            persistent.Chat.Messages = new ObservableCollection<Message>(seedMessages);

            var subEnv = new PreGenerationEnv(persistent);

            // 执行修饰器树（与 SubAgentNode / PostSubAgentNode 一致）
            try
            {
                var ctx = new PreNodeExecutionContext(subEnv, ct);
                var result = await rootNode.ExecuteAsync(ctx);
                if (!result.Success)
                    return Fail(scope, config, ErrorCodes.TreeFailed,
                        $"[SubAgent Tree Error: {result.Message}]", result.Message, activity);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fail(scope, config, ErrorCodes.TreeFailed, $"[SubAgent Tree Error: {ex.Message}]", ex.Message, activity);
            }

            if (subEnv.Transient.API == null)
                return Fail(scope, config, ErrorCodes.NoApi,
                    "Error: No API configured for SubAgent. Add an APISelectNode to the modifier tree.",
                    "No API configured for SubAgent.", activity);

            var api = subEnv.Transient.API.ChatClient;
            var tools = subEnv.Transient.Tools;
            var toolDefs = tools.Select(t => t.GetDefinition()).ToList();

            var promptCtx = new SubAgentPromptContext(
                subEnv.Transient.Fragments.Select(s => (s.Message, s.From)));

            // 后处理器：始终走后生成管线（对齐主流程）。
            // 工具调用由这棵树里的工具节点执行，这里靠前后 Id 快照找出它们写进虚拟 Chat 的消息。
            Func<ChatMessage, Task<SubAgentPostRound>>? postProcessor = null;
            if (_postGenerationManager != null)
            {
                var postAgent = Agent.Create("__sub_post__", "");
                postAgent.PostGenerationTreeJson = config.PostGenerationTreeJson ?? "";
                var fragments = subEnv.Transient.Fragments;
                var mgr = _postGenerationManager;
                var cfgName = config.Name;
                var roundTools = tools;
                postProcessor = async msg =>
                {
                    var beforeIds = new HashSet<Guid>(persistent.Chat.Messages.Select(m => m.Id));
                    try
                    {
                        var result = await mgr.ExecuteAsync(postAgent, msg, fragments, persistent,
                            new PostPipelineContext { Tools = roundTools }, ct);
                        var appended = persistent.Chat.Messages
                            .Where(m => !beforeIds.Contains(m.Id))
                            .ToList();
                        return new SubAgentPostRound
                        {
                            ResponseMessage = result.ResponseMessage,
                            LoopDirective = result.LoopDirective,
                            Appended = appended,
                            Suspension = result.Suspension
                        };
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // 子代理内部的工具/交互被取消：与主流程一致，向上抛而不是伪装成后处理失败。
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _debugOutput.Write("SubAgentToolV2", "PostGeneration",
                            $"[SubAgentToolV2] Post-Generation failed for '{cfgName}': {ex}");
                        return new SubAgentPostRound { ResponseMessage = msg };
                    }
                };
            }

            // 环境重建函数：每轮结束后重执行修饰器树。
            // 内存路径保持「种子消息 + conversation」，不依赖落盘成功。
            Func<List<(ChatMessage, PromptBuilder.From)>, Task<List<ContextSegment>>>? rebuildFragments = async (conversation) =>
            {
                var fullChatMessages = new List<Message>(seedMessages);
                fullChatMessages.AddRange(conversation.Select(a => SubAgentSessionMessages.FromPrompt(a)));

                persistent.Chat.Messages = new ObservableCollection<Message>(fullChatMessages);
                persistent.Chat.NormalizeOrder();
                var newEnv = new PreGenerationEnv(persistent);
                var newCtx = new PreNodeExecutionContext(newEnv, ct);
                await rootNode.ExecuteAsync(newCtx);
                return newEnv.Transient.Fragments.ToList();
            };

            // 增量落盘：每条 assistant / 工具结果立刻写回会话
            Action<(ChatMessage Message, PromptBuilder.From From)> onMessageAppended =
                appended => scope.Append(SubAgentSessionMessages.FromPrompt(appended));

            var host = new SubAgentLoopHost(promptCtx, postProcessor, rebuildFragments, onMessageAppended, activity);
            var loop = new ToolCallLoop();

            try
            {
                await loop.RunAsync(api, toolDefs, host,
                    maxRounds: Int32.MaxValue,
                    ct: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 取消不能落成 LoopFailed；作用域在 RunCoreAsync 里留痕后继续上抛。
                throw;
            }
            catch (Exception ex)
            {
                return Fail(scope, config, ErrorCodes.LoopFailed, $"[SubAgent Error: {ex.Message}]", ex.Message, activity);
            }
            finally
            {
                // 释放子代理生成期间注册的会话级资源（如 MCP 连接）。
                if (persistent.Resources.Count > 0)
                {
                    try
                    {
                        await persistent.Resources.DisposeAsync();
                    }
                    catch (Exception ex)
                    {
                        _debugOutput.Write("SubAgentToolV2", "ResourceCleanup",
                            $"[SubAgentToolV2] Generation-scoped resource cleanup failed: {ex}");
                    }
                }
            }

            if (host.Suspension != null)
                return Suspend(scope, config, host.Suspension, activity);

            var mode = string.IsNullOrWhiteSpace(config.OutputMode) ? "LastMessage" : config.OutputMode;
            var outputText = SubAgentFormatter.Format(mode, host.CurrentContext);
            scope.Complete(outputText);
            activity?.Complete();

            // FullJson 直接嵌入结构化数组，不在信封里再套一层字符串转义。
            object output = mode == "FullJson"
                ? SubAgentFormatter.BuildTranscript(host.CurrentContext)
                : outputText;

            // 思考是独立可选字段：输出模式为 None 时子代理不向父级返回任何内容，开关也就不生效。
            var thinking = config.IncludeThinking && mode != "None"
                ? SubAgentFormatter.CollectThinking(host.CurrentContext)
                : null;

            return OkEnvelope(SuccessEnvelope(scope, config, output, thinking));
        }

        /// <summary>
        /// 子代理在 ask_user 上挂起：保存 pending、把会话置为 WaitingForInput，
        /// 并向父 Agent 返回普通工具结果（不是失败）。父 Agent 通过 subagent_resume 恢复。
        /// </summary>
        private ToolResult Suspend(SubAgentSessionRunScope scope, SubAgentConfig config, ToolSuspension suspension,
            SubAgentActivityRun? activity = null)
        {
            var pending = new SubAgentPendingInteraction
            {
                InteractionId = Guid.NewGuid(),
                ToolCallId = suspension.ToolCallId,
                Title = suspension.Request.Title,
                Message = suspension.Request.Message,
                CreatedAt = DateTime.Now,
                ExpiresAt = suspension.RequestedTimeout is { } timeout
                    ? DateTime.Now + timeout
                    : null,
                Fields = suspension.Request.Form?.Fields
                    .Select(field => new SubAgentPendingField
                    {
                        Name = field.Name,
                        Kind = field.Kind.ToString(),
                        Label = field.Label,
                        Options = field.Options?.ToList(),
                        Required = field.Required,
                        Placeholder = field.Placeholder,
                        Value = field.Value
                    })
                    .ToList() ?? []
            };

            if (!scope.Suspend(pending))
            {
                activity?.Fail(ErrorCodes.SessionStoreError);
                return OkEnvelope(ErrorEnvelope(scope.Session.Id, config.Name,
                    ErrorCodes.SessionStoreError,
                    "The sub-agent suspended but the pending interaction could not be persisted.",
                    scope));
            }

            activity?.Suspend();
            return OkEnvelope(SuspensionEnvelope(scope, config, pending));
        }

        private static ToolEnvelope SuspensionEnvelope(
            SubAgentSessionRunScope scope, SubAgentConfig config, SubAgentPendingInteraction pending)
        {
            var envelope = new ToolEnvelope
            {
                Ok = true,
                SessionId = scope.Session.Id.ToString(),
                Subagent = config.Name,
                Status = "waiting_for_input",
                MessageCount = scope.Session.Messages.Count,
                InteractionId = pending.InteractionId.ToString(),
                Question = new
                {
                    title = pending.Title,
                    message = pending.Message,
                    fields = pending.Fields,
                    expires_at = pending.ExpiresAt
                },
                Message = "The sub-agent is suspended. Call subagent_resume with this session_id, " +
                          "interaction_id and an answer. If you need the user, call ask_user first."
            };
            ApplyPersistState(envelope, scope);
            return envelope;
        }

        #region 结果信封

        private ToolResult Fail(SubAgentSessionRunScope scope, SubAgentConfig config,
            string code, string displayMessage, string? detail, SubAgentActivityRun? activity = null)
        {
            activity?.Fail(code);
            scope.Fail(code, detail ?? displayMessage);
            return OkEnvelope(ErrorEnvelope(scope.Session.Id, config.Name, code, displayMessage, scope));
        }

        /// <summary>
        /// 子代理的"业务失败"是信封里的 <c>ok:false</c>，不是 <see cref="ToolResultStatus.Failed"/>：
        /// 信封里的 <c>session_id</c> 必须让模型看到（用于续聊），而 Failed 结果会被执行节点
        /// 改写成 <c>[Tool error]</c> 文本并丢掉信封。
        /// </summary>
        private static ToolResult OkEnvelope(ToolEnvelope envelope) => ToolResult.Ok(Serialize(envelope));

        private static ToolEnvelope SuccessEnvelope(
            SubAgentSessionRunScope scope, SubAgentConfig config, object output, List<string>? thinking)
        {
            var envelope = new ToolEnvelope
            {
                Ok = true,
                SessionId = scope.Session.Id.ToString(),
                Subagent = config.Name,
                Status = StatusText(scope.Session.Status),
                MessageCount = scope.Session.Messages.Count,
                Output = output,
                Thinking = thinking is { Count: > 0 } ? thinking : null
            };
            ApplyPersistState(envelope, scope);
            return envelope;
        }

        private static ToolEnvelope ErrorEnvelope(
            Guid? sessionId, string? subagentName, string code, string error, SubAgentSessionRunScope? scope = null)
        {
            var envelope = new ToolEnvelope
            {
                Ok = false,
                SessionId = sessionId?.ToString(),
                Subagent = subagentName,
                Status = scope != null ? StatusText(scope.Session.Status) : null,
                MessageCount = scope?.Session.Messages.Count,
                Code = code,
                Error = error
            };
            if (scope != null)
                ApplyPersistState(envelope, scope);
            return envelope;
        }

        private static void ApplyPersistState(ToolEnvelope envelope, SubAgentSessionRunScope scope)
        {
            if (scope.PersistError == null)
                return;

            // 落盘失败不中断调用，但必须让调用方看到结果没有持久化
            envelope.Persisted = false;
            envelope.PersistError = scope.PersistError;
        }

        private static string StatusText(SubAgentSessionStatus status) => status switch
        {
            SubAgentSessionStatus.Running => "running",
            SubAgentSessionStatus.Completed => "completed",
            SubAgentSessionStatus.Failed => "failed",
            SubAgentSessionStatus.WaitingForInput => "waiting_for_input",
            _ => status.ToString().ToLowerInvariant()
        };

        private static string Serialize(ToolEnvelope envelope)
            => JsonConvert.SerializeObject(envelope, Formatting.None);

        private sealed class ToolEnvelope
        {
            [JsonProperty("ok")] public bool Ok { get; set; }

            [JsonProperty("session_id", NullValueHandling = NullValueHandling.Ignore)]
            public string? SessionId { get; set; }

            [JsonProperty("subagent", NullValueHandling = NullValueHandling.Ignore)]
            public string? Subagent { get; set; }

            [JsonProperty("status", NullValueHandling = NullValueHandling.Ignore)]
            public string? Status { get; set; }

            [JsonProperty("message_count", NullValueHandling = NullValueHandling.Ignore)]
            public int? MessageCount { get; set; }

            [JsonProperty("interaction_id", NullValueHandling = NullValueHandling.Ignore)]
            public string? InteractionId { get; set; }

            [JsonProperty("question", NullValueHandling = NullValueHandling.Ignore)]
            public object? Question { get; set; }

            [JsonProperty("message", NullValueHandling = NullValueHandling.Ignore)]
            public string? Message { get; set; }

            [JsonProperty("output", NullValueHandling = NullValueHandling.Ignore)]
            public object? Output { get; set; }

            /// <summary>子代理各轮 assistant 的思考原文（按轮次顺序）；仅配置开启且输出模式不为 None 时出现。</summary>
            [JsonProperty("thinking", NullValueHandling = NullValueHandling.Ignore)]
            public List<string>? Thinking { get; set; }

            [JsonProperty("code", NullValueHandling = NullValueHandling.Ignore)]
            public string? Code { get; set; }

            [JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)]
            public string? Error { get; set; }

            [JsonProperty("persisted", NullValueHandling = NullValueHandling.Ignore)]
            public bool? Persisted { get; set; }

            [JsonProperty("persist_error", NullValueHandling = NullValueHandling.Ignore)]
            public string? PersistError { get; set; }
        }

        #endregion

        private PreGenerationNodeWrapper? ResolveTree(SubAgentConfig config, IKVDataService kvData)
        {
            if (!config.UseSharedPreset && !string.IsNullOrEmpty(config.ModifierTreeJson))
                return _serializer.Deserialize(config.ModifierTreeJson);

            if (config.UseSharedPreset && !string.IsNullOrEmpty(config.ModifierPresetId))
            {
                var presets = PipelinePresetStore.ReadAll<PreGenerationPreset>(kvData, GenerationPipeline.PreGeneration);
                var preset = presets.FirstOrDefault(p => p.Id == config.ModifierPresetId);
                if (preset != null)
                    return _serializer.Deserialize(preset.RootNodeJson);
            }

            return null;
        }

        private static SubAgentConfig? LoadConfig(IKVDataService kvData, string guid)
        {
            var json = kvData.Read("SubAgent", "configs");
            var configs = JsonConvert.DeserializeObject<List<SubAgentConfig>>(json ?? "[]") ?? [];
            return configs.FirstOrDefault(c => c.Guid.ToString() == guid);
        }

        private class SubAgentEntry
        {
            public string ConfigGuid { get; set; } = "";
            public string ConfigName { get; set; } = "";
            public SubAgentConfig Config { get; set; } = null!;
            public SubAgentToolOptions Options { get; set; } = SubAgentToolOptions.InheritParent;
        }

        private class SubAgentCallArgs
        {
            [JsonProperty("subagent")] public string? subagent { get; set; }
            [JsonProperty("task")] public string? task { get; set; }

            /// <summary>续聊目标会话。模型偶尔会照抄用户的说法写成 chat_id，这里一并接受。</summary>
            [JsonProperty("session_id")] public string? session_id { get; set; }

            [JsonProperty("chat_id")] public string? chat_id { get; set; }

            [JsonProperty("title")] public string? title { get; set; }
        }

        private static Agent CreateVirtualAgent(Guid guid)
        {
            var agent = Agent.Create("sub", "");
            agent.Guid = guid;
            return agent;
        }
    }
}
