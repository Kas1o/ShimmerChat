using Newtonsoft.Json.Linq;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Generation.ToolUi;

namespace ShimmerChatBuiltin.AskUser
{
    /// <summary>
    /// 向用户提问并等待回答。数据结构化接口 <see cref="IToolV3"/>，实现"现时交互"语义：
    /// <para>
    /// 请求发出后工具在内部等待（默认无限），用户提交 → 答案作为工具结果返回，本轮 loop 继续；
    /// 用户跳过 → 返回 skipped；生成被取消（用户点停止 / 发新消息）→ 抛
    /// <see cref="OperationCanceledException"/>，由执行节点中止本轮，不写伪造结果。
    /// </para>
    /// <para>
    /// 构造期通过 <see cref="PersistentEnv.Capabilities"/> 取得 <see cref="IUserInteractionCapability"/>；
    /// 没有能力时工具不会被创建，执行节点返回 <c>TOOL_CAPABILITY_UNAVAILABLE</c>，不会进入模型工具列表。
    /// Consume 子代理拿到的是 <see cref="ISuspendingInteractionCapability"/>：请求返回 Suspended，
    /// 工具转成 <see cref="ToolResultStatus.Suspended"/>，由子代理 loop 挂起、父 Agent 通过
    /// <c>subagent_resume</c> 回答，绝不在工具内伪造答案或空等。
    /// </para>
    /// </summary>
    public class AskUserToolV2 : IAutoCreateToolV2, IToolV3, ISuspendableTool
    {
        /// <summary>选项上限：防止模型把整篇文章塞进单选列表。</summary>
        private const int MaxOptions = 12;

        /// <summary>超时上限（秒）。模型可以指定等待多久，但不能要求等上一整天。</summary>
        private const int MaxTimeoutSeconds = 3600;

        private readonly PersistentEnv _env;
        private readonly IUserInteractionCapability _interactions;

        public static string NameKey => "tool.ask_user";
        public static string DescriptionKey => "tool.ask_user.desc";
        public static string[] CategoryKeys => ["category.tool", "category.general"];

        public AskUserToolV2(PersistentEnv env, IUserInteractionCapability interactions)
        {
            _env = env ?? throw new ArgumentNullException(nameof(env));
            _interactions = interactions ?? throw new ArgumentNullException(nameof(interactions));
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env)
            => new AskUserToolV2(env, env.Capabilities.Require<IUserInteractionCapability>());

        /// <summary>
        /// Consume 策略下能力是 SuspendingInteractionCapability：ask_user 会返回 Suspended，
        /// 执行节点必须把子代理 loop 停下，交给父 Agent 回答后恢复。
        /// </summary>
        public bool CanSuspend => _interactions is ISuspendingInteractionCapability;

        public Tool GetDefinition() => new()
        {
            name = "ask_user",
            description =
                "Ask the user a question and wait for their answer. Use it when you need a decision, " +
                "a preference, or information only the user can provide. The user may answer, skip the " +
                "question, or the wait may time out — the returned status tells you which happened, " +
                "and it is authoritative: never assume an answer that was not returned.",
            parameters =
            [
                (new ToolParameter
                {
                    name = "question",
                    type = ParameterType.String,
                    description = "The question to show the user. Keep it short and specific."
                }, true),
                (new ToolParameter
                {
                    name = "options",
                    type = ParameterType.Array,
                    description = "Optional candidate answers rendered as a single-select list. " +
                                  "Leave empty when the answer should be free text."
                }, false),
                (new ToolParameter
                {
                    name = "allow_free_text",
                    type = ParameterType.Boolean,
                    description = "When options are given, also allow the user to type a custom answer."
                }, false),
                (new ToolParameter
                {
                    name = "timeout_seconds",
                    type = ParameterType.Number,
                    description = "How long to wait before giving up, in seconds. " +
                                  "0 or omitted waits until the user answers or the generation is stopped. " +
                                  $"Maximum {MaxTimeoutSeconds}. On timeout the result status is 'timed_out' — " +
                                  "continue without the user's input."
                }, false)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            if (!context.TryGetArguments<AskUserArguments>(out var args, out var argumentError) || args == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            var question = args.question?.Trim();
            if (string.IsNullOrWhiteSpace(question))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'question' is required.");

            var options = NormalizeOptions(args.options);

            var (timeout, timeoutError) = ResolveTimeout(args.timeout_seconds);
            if (timeoutError != null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, timeoutError);

            var request = new ToolInteractionRequest
            {
                ToolName = "ask_user",
                Title = question,
                Form = ToolUiForm.Ask(question, options, args.allow_free_text)
            };

            // 无超时（默认）：等待的终点是"用户回答 / 跳过 / 生成被取消"三者之一。
            // 有超时：到点后返回 timed_out，本轮 loop 继续。
            var result = await _interactions.RequestAsync(request, timeout, ct);

            _env.DebugOutput.Write("AskUserTool", "Interaction",
                $"Chat {_env.ChatGuid}: ask_user finished with '{result.Outcome}' " +
                $"(timeout: {(timeout is { } t ? $"{t.TotalSeconds:0}s" : "none")}).");

            if (result.Outcome == ToolInteractionOutcome.Suspended)
            {
                // Consume：不在工具内等待；把控制权交回子代理 loop，由父 Agent 回答后恢复。
                return ToolResult.Suspend(new ToolSuspension
                {
                    ToolCallId = context.ToolCallId,
                    ToolName = "ask_user",
                    Request = request,
                    RequestedTimeout = timeout
                });
            }

            return ToolResult.Ok(result.ToModelJson());
        }

        /// <summary>
        /// 解析模型给出的超时。0 / 缺省 = 无限等待；负数与超上限是明确的参数错误，
        /// 不做静默截断（截断会让模型以为自己的超时生效了）。
        /// </summary>
        private static (TimeSpan? Timeout, string? Error) ResolveTimeout(int? seconds)
        {
            if (seconds is null || seconds == 0)
                return (null, null);

            if (seconds < 0)
                return (null,
                    "'timeout_seconds' must be 0 (wait indefinitely) or a positive number of seconds.");

            if (seconds > MaxTimeoutSeconds)
                return (null, $"'timeout_seconds' must not exceed {MaxTimeoutSeconds}.");

            return (TimeSpan.FromSeconds(seconds.Value), null);
        }

        /// <summary>
        /// 把模型给的 options 归一化成字符串列表。允许"字符串数组"与"换行/逗号分隔的字符串"两种形态
        /// （部分模型不严格遵守 Array 类型），归一化行为会写进 DebugOutput，不做静默处理。
        /// </summary>
        private IReadOnlyList<string> NormalizeOptions(JToken? raw)
        {
            if (raw == null || raw.Type == JTokenType.Null)
                return Array.Empty<string>();

            IEnumerable<string> items;
            switch (raw.Type)
            {
                case JTokenType.Array:
                    items = raw.Children().Select(c => c.Type == JTokenType.String ? c.Value<string>()! : c.ToString());
                    break;

                case JTokenType.String:
                    var text = raw.Value<string>() ?? string.Empty;
                    items = text.Split(['\n', '\r', ',', ';', '|'], StringSplitOptions.RemoveEmptyEntries);
                    _env.DebugOutput.Write("AskUserTool", "Interaction",
                        "ask_user: 'options' was a string, split into a list. Models should pass an array.");
                    break;

                default:
                    items = [raw.ToString()];
                    _env.DebugOutput.Write("AskUserTool", "Interaction",
                        $"ask_user: 'options' had unexpected type '{raw.Type}', coerced to a single option.");
                    break;
            }

            var result = new List<string>();
            foreach (var item in items)
            {
                var option = item.Trim();
                if (option.Length == 0) continue;
                if (result.Contains(option, StringComparer.Ordinal)) continue;

                result.Add(option);
                if (result.Count >= MaxOptions)
                {
                    _env.DebugOutput.Write("AskUserTool", "Interaction",
                        $"ask_user: options truncated to {MaxOptions} items.");
                    break;
                }
            }

            return result;
        }

        private sealed class AskUserArguments
        {
            public string? question { get; set; }
            public JToken? options { get; set; }
            public bool allow_free_text { get; set; }

            /// <summary>等待秒数；0 或缺省表示一直等到用户回答。</summary>
            public int? timeout_seconds { get; set; }
        }
    }
}
