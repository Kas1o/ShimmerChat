using SharperLLM.FunctionCalling;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin
{
    /// <summary>
    /// 设置当前对话名称。实现 <see cref="IToolV3"/>：参数非法返回结构化失败；
    /// 保存是同步 KV 写入，但执行前仍响应取消令牌。
    /// </summary>
    public class SetChatNameToolV2 : IAutoCreateToolV2, IToolV3
    {
        private readonly IKVDataService _kvData;
        private readonly Chat _chat;

        public static string NameKey => "tool.set_chat_name";
        public static string DescriptionKey => "tool.set_chat_name.desc";
        public static string[] CategoryKeys => ["category.chat"];

        public SetChatNameToolV2() { }

        private SetChatNameToolV2(IKVDataService kvData, Chat chat)
        {
            _kvData = kvData;
            this._chat = chat;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new SetChatNameToolV2(env.KVData, env.Chat);

        public Tool GetDefinition() => new()
        {
            name = "set_chat_name",
            description = "set name for current chat, invoke when topic update or user first input. do not use this tool frequently.",
            parameters =
            [
                (new ToolParameter { name = "name", type = ParameterType.String, description = "new name for current chat" }, true)
            ]
        };

        public Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<SetChatNameArguments>(out var args, out var argumentError) || args == null)
                return Task.FromResult(ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                    argumentError ?? "Invalid arguments."));

            var name = args.name?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                return Task.FromResult(ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments, "'name' is required."));

            _chat.Name = name;
            _chat.Save(_kvData);
            return Task.FromResult(ToolResult.Ok($"Chat name updated to: {name}"));
        }

        private sealed class SetChatNameArguments
        {
            public string? name { get; set; }
        }
    }
}
