using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;
using ShimmerChatBuiltin.Variable;

namespace ShimmerChatBuiltin.Variable
{
    /// <summary>
    /// 变量管理工具（get / set / delete / list / search）。
    /// 实现 <see cref="IToolV3"/>：参数/类型错误返回结构化失败；
    /// "变量不存在"不是错误，作为普通结果告诉模型。KV 读写是同步的，执行前响应取消令牌。
    /// </summary>
    public class VariableToolV2 : IAutoCreateToolV2, IToolV3
    {
        private readonly IKVDataService _kvData;
        private readonly Guid _chatGuid;
        private readonly Guid _agentGuid;

        public static string NameKey => "tool.variable";
        public static string DescriptionKey => "tool.variable.desc";
        public static string[] CategoryKeys => ["category.variable"];

        public VariableToolV2() { }

        private VariableToolV2(IKVDataService kvData, Guid chatGuid, Guid agentGuid)
        {
            _kvData = kvData;
            _chatGuid = chatGuid;
            _agentGuid = agentGuid;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new VariableToolV2(env.KVData, env.ChatGuid, env.AgentGuid);

        public Tool GetDefinition() => new()
        {
            name = "VariableTool",
            description = "A tool for managing variables. Supports: get, set, delete, list, search. Variables can be scoped to 'agent' or 'chat'.",
            parameters =
            [
                (new ToolParameter { name = "action", type = ParameterType.String, description = "Action: get, set, delete, list, search.", @enum = ["get", "set", "delete", "list", "search"] }, true),
                (new ToolParameter { name = "name", type = ParameterType.String, description = "Variable name." }, false),
                (new ToolParameter { name = "value", type = ParameterType.String, description = "Value to set." }, false),
                (new ToolParameter { name = "scope", type = ParameterType.String, description = "Scope: agent or chat.", @enum = ["agent", "chat"] }, false),
                (new ToolParameter { name = "type", type = ParameterType.String, description = "Data type: string, int, float.", @enum = ["string", "int", "float", "str", "integer"] }, false)
            ]
        };

        public Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<VariableAction>(out var action, out var argumentError) ||
                action == null)
                return Task.FromResult(ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments."));

            return Task.FromResult(action.Action?.ToLowerInvariant() switch
            {
                "get" => HandleGet(action),
                "set" => HandleSet(action),
                "delete" => HandleDelete(action),
                "list" => HandleList(action),
                "search" => HandleSearch(action),
                null or "" => ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'action' is required."),
                _ => ToolResult.Fail(ToolErrorCodes.InvalidArguments, $"Unknown action '{action.Action}'.")
            });
        }

        private ToolResult HandleGet(VariableAction action)
        {
            if (string.IsNullOrEmpty(action.Name))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'name' is required for 'get'.");

            var v = VariableManager.GetVariableFromAggregated(_kvData, _chatGuid, _agentGuid, action.Name);
            // 变量不存在是正常查询结果，不是工具失败。
            if (v == null) return ToolResult.Ok($"Variable '{action.Name}' not found.");

            return ToolResult.Ok(
                $"Variable: {v.Name}\nScope: {v.Scope}\nType: {v.Type}\nValue: {v.GetValueAsString()}");
        }

        private ToolResult HandleSet(VariableAction action)
        {
            if (string.IsNullOrEmpty(action.Name))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'name' is required for 'set'.");

            if (string.IsNullOrEmpty(action.Value))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'value' is required for 'set'.");

            var scope = action.Scope?.ToLowerInvariant() switch { "agent" => VariableScope.Agent, _ => VariableScope.Chat };
            var type = action.Type?.ToLowerInvariant() switch { "float" or "double" => VariableType.Float, "int" or "integer" => VariableType.Int, _ => VariableType.String };

            var value = ParseValue(action.Value, type);
            if (value == null)
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"Cannot convert '{action.Value}' to {type}.");

            var variable = new Variable { Name = action.Name, Type = type, Scope = scope };
            variable.SetValue(value);

            if (scope == VariableScope.Agent) VariableManager.SetAgentVariable(_kvData, _agentGuid, variable);
            else VariableManager.SetChatVariable(_kvData, _chatGuid, variable);

            return ToolResult.Ok(
                $"Variable '{action.Name}' set successfully. Type: {type}, Value: {variable.GetValueAsString()}");
        }

        private ToolResult HandleDelete(VariableAction action)
        {
            if (string.IsNullOrEmpty(action.Name))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'name' is required for 'delete'.");

            var scope = action.Scope?.ToLowerInvariant() switch { "agent" => VariableScope.Agent, _ => VariableScope.Chat };
            if (scope == VariableScope.Agent) VariableManager.RemoveAgentVariable(_kvData, _agentGuid, action.Name);
            else VariableManager.RemoveChatVariable(_kvData, _chatGuid, action.Name);
            return ToolResult.Ok($"Variable '{action.Name}' deleted.");
        }

        private ToolResult HandleList(VariableAction action)
        {
            var variables = VariableManager.GetAggregatedVariables(_kvData, _chatGuid, _agentGuid);
            var filtered = action.Scope?.ToLowerInvariant() switch
            {
                "agent" => variables.Variables.Where(v => v.Scope == VariableScope.Agent).ToList(),
                "chat" => variables.Variables.Where(v => v.Scope == VariableScope.Chat).ToList(),
                _ => variables.Variables
            };

            if (filtered.Count == 0) return ToolResult.Ok("No variables found.");

            var sb = new StringBuilder();
            sb.AppendLine($"Found {filtered.Count} variable(s):\n");
            foreach (var v in filtered)
                sb.AppendLine($"{v.Scope} {v.Name} ({v.Type}) = {v.GetValueAsString()}");
            return ToolResult.Ok(sb.ToString());
        }

        private ToolResult HandleSearch(VariableAction action)
        {
            if (string.IsNullOrEmpty(action.Name))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'name' (search pattern) is required for 'search'.");

            var variables = VariableManager.GetAggregatedVariables(_kvData, _chatGuid, _agentGuid);
            var matched = variables.Variables
                .Where(v => v.Name.Contains(action.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matched.Count == 0)
                return ToolResult.Ok($"No variables matching '{action.Name}'.");

            var sb = new StringBuilder();
            sb.AppendLine($"Found {matched.Count} variable(s) matching '{action.Name}':\n");
            foreach (var v in matched)
                sb.AppendLine($"{v.Scope} {v.Name} ({v.Type}) = {v.GetValueAsString()}");
            return ToolResult.Ok(sb.ToString());
        }

        private static object? ParseValue(string value, VariableType type) => type switch
        {
            VariableType.String => value,
            VariableType.Int => long.TryParse(value, out var i) ? i : null,
            VariableType.Float => double.TryParse(value, out var f) ? f : null,
            _ => null
        };
    }

    public class VariableAction
    {
        [Newtonsoft.Json.JsonProperty("action")]
        public string? Action { get; set; }

        [Newtonsoft.Json.JsonProperty("name")]
        public string? Name { get; set; }

        [Newtonsoft.Json.JsonProperty("value")]
        public string? Value { get; set; }

        [Newtonsoft.Json.JsonProperty("scope")]
        public string? Scope { get; set; }

        [Newtonsoft.Json.JsonProperty("type")]
        public string? Type { get; set; }
    }
}
