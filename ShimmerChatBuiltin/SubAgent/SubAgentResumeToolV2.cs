using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.SubAgent
{
    /// <summary>
    /// 恢复一个因 Consume 交互而挂起的子代理。父 Agent 从 subagent_call 的
    /// <c>waiting_for_input</c> 信封拿到 session_id / interaction_id，回答后调用本工具。
    /// <para>
    /// 只负责协议入口；真正的会话校验、tool_result 写入与 loop 重入由
    /// <see cref="SubAgentToolV2.ResumeAsync"/> 完成。
    /// </para>
    /// </summary>
    public sealed class SubAgentResumeToolV2 : IToolV3
    {
        public const string ToolName = "subagent_resume";

        private readonly SubAgentToolV2 _owner;

        public SubAgentResumeToolV2(SubAgentToolV2 owner)
            => _owner = owner ?? throw new ArgumentNullException(nameof(owner));

        public Tool GetDefinition() => new()
        {
            name = ToolName,
            description =
                "Resume a sub-agent that is waiting for input (subagent_call returned status=waiting_for_input). " +
                "Pass the same session_id and interaction_id, plus an answer object matching the question fields. " +
                "Use outcome='skipped' only if you explicitly decide not to answer. " +
                "If you need information from the user, call ask_user first, then resume with its answer.",
            parameters =
            [
                (new ToolParameter
                {
                    name = "session_id",
                    type = ParameterType.String,
                    description = "The session_id returned by subagent_call."
                }, true),
                (new ToolParameter
                {
                    name = "interaction_id",
                    type = ParameterType.String,
                    description = "The interaction_id from the waiting_for_input envelope."
                }, true),
                (new ToolParameter
                {
                    name = "answer",
                    type = ParameterType.Object,
                    description = "Answer object keyed by the question field names (e.g. {\"choice\":\"Postgres\"}). " +
                                  "Required when outcome is 'answered'."
                }, false),
                (new ToolParameter
                {
                    name = "outcome",
                    type = ParameterType.String,
                    description = "answered (default) or skipped. Skipped is a deliberate parent-agent decision, " +
                                  "not an automatic fallback.",
                    @enum = ["answered", "skipped"]
                }, false),
                (new ToolParameter
                {
                    name = "reason",
                    type = ParameterType.String,
                    description = "Optional reason when outcome is 'skipped'."
                }, false)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            if (!context.TryGetArguments<ResumeArgs>(out var args, out var error) || args == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, error ?? "Invalid arguments.");

            return await _owner.ResumeAsync(
                args.session_id, args.interaction_id, args.answer,
                args.outcome, args.reason, ct);
        }

        private sealed class ResumeArgs
        {
            [JsonProperty("session_id")] public string? session_id { get; set; }
            [JsonProperty("interaction_id")] public string? interaction_id { get; set; }
            [JsonProperty("answer")] public JObject? answer { get; set; }
            [JsonProperty("outcome")] public string? outcome { get; set; }
            [JsonProperty("reason")] public string? reason { get; set; }
        }
    }
}
