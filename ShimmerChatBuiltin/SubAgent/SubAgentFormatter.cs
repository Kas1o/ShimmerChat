using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.Util;

namespace ShimmerChatBuiltin.SubAgent
{
    /// <summary>
    /// SubAgent 输出格式化：LastMessage / FullJson / None。
    /// </summary>
    public static class SubAgentFormatter
    {
        /// <summary>
        /// 根据 OutputMode 格式化消息列表。
        /// </summary>
        public static string Format(string outputMode, SubAgentPromptContext ctx)
        {
            switch (outputMode)
            {
                case "FullJson":
                    return BuildTranscript(ctx).ToString(Formatting.Indented);
                case "None":
                    return "";
                case "LastMessage":
                default:
                    return ctx.LastAssistantContent ?? "";
            }
        }

        /// <summary>
        /// 结构化交互记录。工具信封直接嵌入这份 JArray，而不是把 JSON 序列化成字符串再放进信封，
        /// 避免调用方看到层层转义的 <c>\"</c>。
        /// </summary>
        public static JArray BuildTranscript(SubAgentPromptContext ctx)
        {
            var items = new JArray();
            foreach (var (message, from) in ctx.Messages)
            {
                var item = new JObject
                {
                    ["role"] = RoleToString(from),
                    ["content"] = message.Content ?? ""
                };

                if (message.toolCalls is { Count: > 0 })
                {
                    item["tool_calls"] = new JArray(message.toolCalls.Select(tc => new JObject
                    {
                        ["name"] = tc.name,
                        ["arguments"] = tc.arguments
                    }));
                }

                items.Add(item);
            }

            return items;
        }

        /// <summary>
        /// 按轮次顺序收集 assistant 的思考内容，空思考不占位。
        /// 供工具信封的 <c>thinking</c> 字段使用：返回的是思考原文数组，不做拼接。
        /// </summary>
        public static List<string> CollectThinking(SubAgentPromptContext ctx)
            => ctx.Messages
                .Where(m => m.From == PromptBuilder.From.assistant && !string.IsNullOrEmpty(m.Message.thinking))
                .Select(m => m.Message.thinking!)
                .ToList();

        private static string RoleToString(PromptBuilder.From from)
        {
            if (from == PromptBuilder.From.user) return "user";
            if (from == PromptBuilder.From.assistant) return "assistant";
            if (from == PromptBuilder.From.system) return "system";
            if (from == PromptBuilder.From.tool_result) return "tool_result";
            return "unknown";
        }
    }
}
