using System.Text.RegularExpressions;
using Newtonsoft.Json;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Misc.Node.PostGeneration
{
    /// <summary>
    /// 自动对话命名策略
    /// </summary>
    public enum AutoChatNameStrategy
    {
        /// <summary>仅当名称为默认日期格式时生成</summary>
        NamePattern,
        /// <summary>同一对话仅生成一次（基于 KVData 标记）</summary>
        GuidFlag,
        /// <summary>每次都重新生成</summary>
        Always
    }

    [NodeInfo("node.auto_chat_name",
        Icon = "✏",
        Color = "var(--node-prompt)",
        CategoryKeys = ["category.chat", "category.post"],
        DescriptionKey = "node.auto_chat_name.desc")]
    public partial class AutoChatNameNode : IPostGenerationNode
    {
        internal const string DefaultSystemPrompt =
            "You are a concise title generator. Generate ONLY the title, no extra text.";

        internal const string DefaultScribanUserTemplate =
            "Based on the following conversation, generate a short and descriptive title (maximum 10 words). " +
            "Output ONLY the title, nothing else. USE THE SAME LANGUAGE.\n\nConversation:\n{{ conversation }}\n\nTitle:";

        [Newtonsoft.Json.JsonIgnore]

        [NodeProperty("prop.auto_chat_name.strategy", Order = 10,
            HintKey = "prop.auto_chat_name.strategy.hint")]
        public AutoChatNameStrategy Strategy { get; set; } = AutoChatNameStrategy.NamePattern;

        /// <summary>
        /// 传入 LLM 的最近 N 条对话轮次
        /// </summary>
        [NodeProperty("prop.auto_chat_name.latest_n", Order = 20,
            HintKey = "prop.auto_chat_name.latest_n.hint")]
        public int LatestN { get; set; } = 10;

        /// <summary>
        /// 自定义生成 Prompt 模板。占位符：{conversation}
        /// </summary>
        [NodeProperty("prop.auto_chat_name.prompt_template", Order = 30,
            HintKey = "prop.auto_chat_name.prompt_template.hint", MultiLine = true)]
        public string PromptTemplate { get; set; } =
            "Based on the following conversation, generate a short and descriptive title (maximum 10 words). Output ONLY the title, nothing else. USE THE SAME LANGUAGE.\n\nConversation:\n{conversation}\n\nTitle:";

        /// <summary>是否用 Scriban 模板生成系统与用户 Prompt；关闭时保留旧的提示词与角色拼接。</summary>
        [NodeProperty("prop.auto_chat_name.use_scriban", Order = 31,
            HintKey = "prop.auto_chat_name.use_scriban.hint")]
        public bool UseScriban { get; set; }

        /// <summary>Scriban 系统提示词模板；与 Template 使用同一组变量。</summary>
        [NodeProperty("prop.auto_chat_name.system_template", Order = 32,
            HintKey = "prop.auto_chat_name.system_template.hint", MultiLine = true)]
        public string SystemTemplate { get; set; } = DefaultSystemPrompt;

        /// <summary>
        /// Scriban 用户提示词模板。可用变量：conversation、current_title、
        /// messages（role / content，内容已按旧规则截断）、message_count。
        /// </summary>
        [NodeProperty("prop.auto_chat_name.template", Order = 33,
            HintKey = "prop.auto_chat_name.template.hint", MultiLine = true)]
        public string Template { get; set; } = DefaultScribanUserTemplate;

        // 默认日期名称模式：yyyy-M-d-HH-mm-ss 或类似格式
        // 例如 2026-7-22-23-59-07（中文区域）或 7-22-2026-11-59-07-PM（英文区域）
        [GeneratedRegex(@"^\d{1,4}-\d{1,2}-\d{1,4}-\d{1,2}-\d{1,2}-\d{1,2}(-.*)?$")]
        private static partial Regex DefaultNamePattern();

        private const string AutoNameKVSection = "AutoChatName";

        public async Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            var loc = context.Env.Persistent.LocService;
            var kvData = context.Env.Persistent.KVData;
            var chatGuid = context.Env.Persistent.ChatGuid;

            // 1. 获取 Chat 实例（优先使用 Persistent 传入的共享实例）
            var chat = context.Env.Persistent.Chat;
            if (chat == null)
                return PostNodeResult.SuccessResult();

            // 2. 根据策略判断是否需要生成名称
            var shouldGenerate = Strategy switch
            {
                AutoChatNameStrategy.GuidFlag => !HasNameFlag(kvData, chatGuid),
                AutoChatNameStrategy.Always => true,
                _ => DefaultNamePattern().IsMatch(chat.Name) // NamePattern
            };

            if (!shouldGenerate)
                return PostNodeResult.SuccessResult();

            // 3. 构建对话文本：从 PreFragments 提取 user/assistant 消息 + 最新 ResponseText
            var conversation = BuildConversationData(context, chat.Name);
            var conversationText = conversation.LegacyText;

            if (string.IsNullOrWhiteSpace(conversationText))
                return PostNodeResult.SuccessResult();

            // 4. 解析 API 配置
            var apiSetting = ResolveAPI(kvData, chatGuid);
            if (apiSetting == null)
                return Fail(NodeErrorCodes.ApiUnavailable, loc["node_err.api_no_settings"]);

            // 5. 填充 Prompt 模板并调用 LLM
            string systemPrompt;
            string promptText;
            if (UseScriban)
            {
                var rendered = RenderPrompts(
                    chat.Name, conversation.LegacyText, conversation.Turns,
                    SystemTemplate, Template, context);
                if (!rendered.Success)
                {
                    return Fail(
                        NodeErrorCodes.TemplateRenderError,
                        loc.Format("node_err.template_render_failed", rendered.ErrorText),
                        rendered.Details);
                }

                systemPrompt = rendered.SystemPrompt ?? string.Empty;
                promptText = rendered.UserPrompt ?? string.Empty;
            }
            else
            {
                systemPrompt = DefaultSystemPrompt;
                promptText = PromptTemplate.Replace("{conversation}", conversationText);
            }

            string? generatedName;
            try
            {
                generatedName = await GenerateNameAsync(
                    apiSetting.ChatClient, systemPrompt, promptText, context.CancellationToken);
            }
            catch (Exception ex)
            {
                return Fail(NodeErrorCodes.ServiceError,
                    loc.Format("node_err.auto_chat_name_generate_failed", ex.Message));
            }

            if (string.IsNullOrWhiteSpace(generatedName))
                return PostNodeResult.SuccessResult();

            // 6. 清理并设置名称
            generatedName = generatedName.Trim();
            // 移除可能的引号包裹
            if (generatedName.Length > 2 &&
                ((generatedName.StartsWith('"') && generatedName.EndsWith('"')) ||
                 (generatedName.StartsWith('\'') && generatedName.EndsWith('\'')) ||
                 (generatedName.StartsWith('「') && generatedName.EndsWith('」'))))
            {
                generatedName = generatedName[1..^1].Trim();
            }

            // 限制名称长度
            if (generatedName.Length > 200)
                generatedName = generatedName[..200];

            chat.Name = generatedName;
            chat.Save(kvData);

            // 7. 如果是 GuidFlag 策略，设置标记防止重复生成
            if (Strategy == AutoChatNameStrategy.GuidFlag)
                SetNameFlag(kvData, chatGuid);

            // 8. 写调试输出
            context.Env.Persistent.DebugOutput.Write("AutoChatName", "Generated",
                $"Chat '{chatGuid}' name set to: {generatedName}");

            return PostNodeResult.SuccessResult();
        }

        /// <summary>
        /// 从 PreFragments 和 ResponseText 构建对话文本
        /// </summary>
        private sealed record ConversationData(string LegacyText, IReadOnlyList<(string Role, string Content)> Turns);

        private ConversationData BuildConversationData(PostNodeExecutionContext context, string currentName)
        {
            var lines = new List<string>();
            lines.Add($"[Current Title: {currentName}]");
            lines.Add("");
            var turns = new List<(string Role, string Content)>();

            // 从 PreFragments 中提取 user 和 assistant 消息（最近 LatestN 条）
            var relevantFragments = context.Env.PreFragments
                .Where(f => f.From == PromptBuilder.From.user || f.From == PromptBuilder.From.assistant)
                .ToList();

            // 取最近 N*2 条（user+assistant 各算一条，所以乘2保留更多上下文）
            var recentFragments = relevantFragments
                .TakeLast(Math.Min(LatestN * 2, relevantFragments.Count))
                .ToList();

            foreach (var frag in recentFragments)
            {
                var role = frag.From == PromptBuilder.From.user ? "User" : "Assistant";
                var content = TruncateContent(frag.Message.Content ?? "", 500);
                lines.Add($"{role}: {content}");
                turns.Add((role, content));
            }

            // 添加最新的 ResponseText
            if (!string.IsNullOrWhiteSpace(context.Env.ResponseText))
            {
                var truncatedResponse = TruncateContent(context.Env.ResponseText, 1000);
                lines.Add($"Assistant: {truncatedResponse}");
                turns.Add(("Assistant", truncatedResponse));
            }

            return new ConversationData(string.Join("\n", lines), turns);
        }

        internal sealed record RenderedPrompts(
            bool Success,
            string? SystemPrompt,
            string? UserPrompt,
            string? Error,
            string? Details)
        {
            public string ErrorText => Error ?? "Unknown template error";
        }

        internal static RenderedPrompts RenderPrompts(
            string currentTitle,
            string conversation,
            IReadOnlyList<(string Role, string Content)> turns,
            string systemTemplate,
            string userTemplate,
            PostNodeExecutionContext? executionContext = null)
        {
            var messages = ScribanPromptRenderer.CreateArray(turns.Select(turn =>
                (object?)ScribanPromptRenderer.CreateObject(
                    ("role", turn.Role),
                    ("content", turn.Content))));
            var nodeModel = ScribanPromptRenderer.CreateModel(
                ("conversation", conversation),
                ("current_title", currentTitle),
                ("messages", messages),
                ("message_count", messages.Count));
            var model = executionContext is null
                ? nodeModel
                : ScribanExecutionContext.CreatePostModel(executionContext, nodeModel);

            var system = ScribanPromptRenderer.Render(systemTemplate, model);
            if (!system.Success)
                return new RenderedPrompts(false, null, null, system.Error, system.Details);

            var user = ScribanPromptRenderer.Render(userTemplate, model);
            if (!user.Success)
                return new RenderedPrompts(false, null, null, user.Error, user.Details);

            return new RenderedPrompts(true, system.Text ?? string.Empty, user.Text ?? string.Empty, null, null);
        }

        private static string TruncateContent(string content, int maxLength)
        {
            if (content.Length <= maxLength)
                return content;
            return content[..maxLength] + "...";
        }

        /// <summary>
        /// 解析 API 配置（与 APISelectNode 相同的逻辑）
        /// </summary>
        private static APISetting? ResolveAPI(IKVDataService kvData, Guid chatGuid)
        {
            var json = kvData.Read("ApiSettings", "apiSetting") ?? "[]";
            var settings = JsonConvert.DeserializeObject<List<ApiConfig>>(json) ?? [];

            if (settings.Count == 0)
                return null;

            ApiConfig? selectedConfig = null;
            var globalGuidStr = kvData.Read("ApiSettings", "selectedAPIGuid");
            if (!string.IsNullOrEmpty(globalGuidStr))
                selectedConfig = settings.FirstOrDefault(s => s.Id.ToString() == globalGuidStr);

            selectedConfig ??= settings[0];

            return selectedConfig.ToAPISetting(chatGuid.ToString());
        }

        /// <summary>
        /// 调用 LLM 生成名称
        /// </summary>
        private static async Task<string?> GenerateNameAsync(
            IChatCompletionClient client, string systemPrompt, string promptText, CancellationToken ct)
        {
            var pb = new PromptBuilder
            {
                System = systemPrompt,
                Messages = new (ChatMessage, PromptBuilder.From)[]
                {
                    (new ChatMessage { Content = promptText }, PromptBuilder.From.user)
                }
            };

            var response = await client.GenerateAsync(pb);
            return response.Body.Content?.Trim();
        }

        /// <summary>
        /// 检查 KVData 中是否已存在自动命名标记
        /// </summary>
        private static bool HasNameFlag(IKVDataService kvData, Guid chatGuid)
        {
            var flag = kvData.Read(AutoNameKVSection, chatGuid.ToString());
            return flag == "1";
        }

        /// <summary>
        /// 在 KVData 中设置自动命名标记
        /// </summary>
        private static void SetNameFlag(IKVDataService kvData, Guid chatGuid)
        {
            kvData.Write(AutoNameKVSection, chatGuid.ToString(), "1");
        }

        private PostNodeResult Fail(string code, string message)
        {
            return PostNodeResult.Failure(code, message);
        }

        private PostNodeResult Fail(string code, string message, string? details)
        {
            return PostNodeResult.Failure(code, message, details);
        }
    }
}
