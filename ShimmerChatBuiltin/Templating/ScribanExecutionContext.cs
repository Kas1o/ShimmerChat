using Scriban.Runtime;
using ShimmerChatBuiltin.Variable;
using ShimmerChatLib;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Templating
{
    /// <summary>
    /// 为所有 Scriban 模板组装统一的执行上下文模型。
    /// <para>
    /// 这里同时提供常用值的顶层变量和真实的上下文/环境对象引用：模板是可信扩展，
    /// 读取能否成功、赋值是否会影响运行状态都由传入对象本身决定，不在这里复制成只读 DTO，
    /// 也不做 IO/成员赋值拦截。节点自己的业务变量通过 overlay 覆盖同名项。
    /// </para>
    /// </summary>
    internal static class ScribanExecutionContext
    {
        public static ScriptObject CreatePreModel(
            PreNodeExecutionContext context,
            ScriptObject? nodeModel = null)
        {
            var env = context.Env;
            var persistent = env.Persistent;
            var model = CreateCommonModel(
                pipeline: "pre",
                context: context,
                env: env,
                persistent: persistent,
                sharedState: env.Transient.SharedState,
                contextFragments: env.Transient.Fragments,
                tools: env.Transient.Tools,
                cancellationToken: context.CancellationToken);

            model["node_id"] = context.CurrentNodeId;
            model["node_name"] = context.CurrentNodeName;
            model["transient"] = env.Transient;
            model["api"] = env.Transient.API;

            // 发起请求前的预生成阶段没有这些后生成状态，保留键并使用 null，方便模板统一判断。
            model["response_text"] = null;
            model["response_message"] = null;
            model["current_message"] = null;
            model["round_index"] = null;
            model["loop_directive"] = null;
            model["tool_calls_handled"] = null;
            model["chat_mutated"] = null;

            return Merge(model, nodeModel);
        }

        public static ScriptObject CreatePostModel(
            PostNodeExecutionContext context,
            ScriptObject? nodeModel = null)
        {
            var env = context.Env;
            var persistent = env.Persistent;
            var model = CreateCommonModel(
                pipeline: "post",
                context: context,
                env: env,
                persistent: persistent,
                sharedState: env.SharedState,
                contextFragments: env.PreFragments,
                tools: env.Tools,
                cancellationToken: context.CancellationToken);

            model["node_id"] = null;
            model["node_name"] = null;
            model["transient"] = null;
            model["api"] = null;
            model["response_text"] = env.ResponseText;
            model["response_message"] = env.ResponseMessage;
            model["current_message"] = env.CurrentMessage;
            model["round_index"] = env.RoundIndex;
            model["loop_directive"] = env.LoopDirective;
            model["tool_calls_handled"] = env.ToolCallsHandled;
            model["chat_mutated"] = env.ChatMutated;

            return Merge(model, nodeModel);
        }

        private static ScriptObject CreateCommonModel(
            string pipeline,
            object context,
            object env,
            PersistentEnv persistent,
            IDictionary<string, object> sharedState,
            IEnumerable<ContextSegment> contextFragments,
            IEnumerable<IToolV2> tools,
            CancellationToken cancellationToken)
        {
            var chat = persistent.Chat;
            var agent = persistent.Agent;
            var kvData = persistent.KVData;
            var userName = kvData.Read("User", "username") ?? "User";
            var charName = agent.Name ?? agent.Guid.ToString();
            var fragmentItems = ScribanPromptRenderer.CreateArray(contextFragments.Cast<object?>());
            var chatMessages = ScribanPromptRenderer.CreateArray(chat.Messages.Cast<object?>());
            var allMessages = ScribanPromptRenderer.CreateArray(chat.AllMessages.Cast<object?>());
            var toolItems = ScribanPromptRenderer.CreateArray(tools.Cast<object?>());

            var model = new ScriptObject
            {
                ["pipeline"] = pipeline,
                ["context"] = context,
                ["env"] = env,
                ["persistent"] = persistent,
                ["chat"] = chat,
                ["agent"] = agent,
                ["user"] = userName,
                ["char"] = charName,
                ["chat_name"] = chat.Name ?? string.Empty,
                ["agent_name"] = agent.Name ?? string.Empty,
                ["chat_guid"] = chat.Guid.ToString(),
                ["agent_guid"] = agent.Guid.ToString(),
                ["shared_state"] = sharedState,
                ["runtime_variables"] = ToVariableMap(
                    VariableManager.GetAggregatedVariables(kvData, chat.Guid, agent.Guid)),
                ["agent_variables"] = ToVariableMap(
                    VariableManager.GetAgentVariables(kvData, agent.Guid)),
                ["chat_variables"] = ToVariableMap(
                    VariableManager.GetChatVariables(kvData, chat.Guid)),
                // 集合给成 Scriban 数组快照，方便 .size 和迭代；元素仍是原始对象引用，
                // 需要实时集合或集合级操作时可走 chat.messages / transient.fragments。
                ["chat_messages"] = chatMessages,
                ["all_messages"] = allMessages,
                ["chat_message_count"] = chatMessages.Count,
                ["all_message_count"] = allMessages.Count,
                ["context_fragments"] = fragmentItems,
                ["pre_fragments"] = fragmentItems,
                ["fragment_count"] = fragmentItems.Count,
                ["tools"] = toolItems,
                ["tool_count"] = toolItems.Count,
                ["shared_state_count"] = sharedState.Count,
                ["generation_context"] = persistent.Context,
                ["environment_descriptor"] = persistent.Environment,
                ["capabilities"] = persistent.Capabilities,
                ["resources"] = persistent.Resources,
                ["cancellation_token"] = cancellationToken,
                ["cancellation_requested"] = cancellationToken.IsCancellationRequested
            };
            return model;
        }

        private static ScriptObject ToVariableMap(VariableSet variables)
        {
            var map = new ScriptObject();
            foreach (var variable in variables.Variables)
                map[variable.Name] = ScribanPromptRenderer.ToScriptValue(variable.GetValue());
            return map;
        }

        private static ScriptObject Merge(ScriptObject common, ScriptObject? nodeModel)
        {
            if (nodeModel is null)
                return common;

            foreach (var key in nodeModel.Keys)
                common[key] = nodeModel[key];
            return common;
        }
    }
}
