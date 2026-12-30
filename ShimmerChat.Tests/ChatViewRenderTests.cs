using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatBuiltin.ChatView.Standard;
using ShimmerChatLib;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Components;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 内置对话界面的渲染冒烟测试：用静态 HTML 渲染器把两个界面真正渲染一遍，
/// 验证宿主传入的上下文契约、注入的服务与分组结果都能落到 DOM 上。
/// </summary>
public class ChatViewRenderTests
{
    private static Message UserMessage(string content) => new()
    {
        sender = Sender.User,
        timestamp = DateTime.Now,
        Content = content
    };

    private static Message UserMessageWithImages(string content, int imageCount) => new()
    {
        sender = Sender.User,
        timestamp = DateTime.Now,
        Content = content,
        Images = Enumerable.Range(0, imageCount)
            .Select(_ => MessageImage.FromBase64("AAAA", "image/png"))
            .ToList()
    };

    private static Message AssistantMessage(string content, params (string id, string name)[] toolCalls) => new()
    {
        sender = Sender.AI,
        timestamp = DateTime.Now,
        Content = content,
        ToolCalls = toolCalls.Length == 0
            ? null
            : toolCalls.Select(tc => new ToolCall { id = tc.id, name = tc.name, arguments = "{}" }).ToList()
    };

    private static Message ToolResultMessage(string content, string id) => new()
    {
        sender = Sender.ToolResult,
        timestamp = DateTime.Now,
        Content = content,
        ApiMessageId = id
    };

    private static Chat BuildChat(params Message[] messages)
    {
        var chat = new Chat { Name = "chat" };
        foreach (var message in messages)
            chat.AddMessage(message);
        return chat;
    }

    private static ChatViewContext BuildContext(
        Chat chat, bool isGenerating = false, StandardChatViewConfig? viewConfig = null)
    {
        var config = viewConfig ?? new StandardChatViewConfig();
        return new ChatViewContext
        {
            Chat = chat,
            Agent = Agent.Create("TestAgent", "intro"),
            Profile = new ChatViewProfile
            {
                Id = ChatViewProfile.DefaultId,
                Name = "Default",
                BaseViewId = "standard",
                ConfigJson = ChatViewConfigCodec.Serialize(config)
            },
            Config = config,
            IsGenerating = () => isGenerating,
            GenerationPhase = () => null,
            SendAsync = _ => Task.CompletedTask,
            SendWithImagesAsync = (_, _) => Task.CompletedTask,
            StopGenerationAsync = () => Task.CompletedTask,
            DeleteMessageAsync = _ => Task.CompletedTask,
            DeleteMessagesFromAsync = _ => Task.CompletedTask,
            RegenerateFromAsync = _ => Task.CompletedTask,
            SelectBranchAsync = _ => Task.CompletedTask,
            ContinueFromAsync = _ => Task.CompletedTask,
            RenameAsync = _ => Task.FromResult(true),
            MarkDirty = () => { },
            RequestRefreshAsync = () => Task.CompletedTask,
            NavigateBackAsync = () => Task.CompletedTask
        };
    }

    private static StandardChatViewConfig AggregatedViewConfig(
        bool expandThinking = false,
        bool expandToolCalls = false,
        bool expandToolResults = false) => new()
        {
            ToolCallDisplayMode = StandardToolCallDisplayMode.Aggregated,
            ThinkingExpandedByDefault = expandThinking,
            ToolCallExpandedByDefault = expandToolCalls,
            ToolResultExpandedByDefault = expandToolResults
        };

    /// <summary>聚合场景：一个回合经过两次「无输出」工具调用后给出最终回答。</summary>
    private static Chat BuildToolLoopChat() => BuildChat(
        UserMessage("ask"),
        AssistantMessage("", ("c1", "read_file")),
        ToolResultMessage("file body", "c1"),
        AssistantMessage("", ("c2", "grep")),
        ToolResultMessage("grep body", "c2"),
        AssistantMessage("final answer"));

    private static async Task<string> RenderAsync<TComponent>(
        ChatViewContext context,
        Action<Mock<IKVDataService>>? configureKv = null,
        ILogger<StandardChatView>? standardViewLogger = null,
        IJSRuntime? jsRuntime = null,
        ILogger<ChatViewShell>? chatViewShellLogger = null)
        where TComponent : IComponent
    {
        using var provider = BuildServices(configureKv, standardViewLogger, jsRuntime, chatViewShellLogger);
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<TComponent>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["Context"] = context }));
            return output.ToHtmlString();
        });
    }

    private static ServiceProvider BuildServices(
        Action<Mock<IKVDataService>>? configureKv = null,
        ILogger<StandardChatView>? standardViewLogger = null,
        IJSRuntime? jsRuntime = null,
        ILogger<ChatViewShell>? chatViewShellLogger = null)
    {
        var display = new Mock<IMessageDisplayService>();
        display
            .Setup(d => d.Render(It.IsAny<string>(), It.IsAny<Chat?>(), It.IsAny<Agent?>()))
            .Returns((string text, Chat? _, Agent? _) => new MarkupString(WebUtility.HtmlEncode(text ?? string.Empty)));
        display
            .Setup(d => d.Render(It.IsAny<string>(), It.IsAny<Chat?>(), It.IsAny<Agent?>(), It.IsAny<bool>()))
            .Returns((string text, Chat? _, Agent? _, bool _) => new MarkupString(WebUtility.HtmlEncode(text ?? string.Empty)));
        display
            .Setup(d => d.Render(It.IsAny<string>(), It.IsAny<Chat?>(), It.IsAny<Agent?>(), It.IsAny<bool>(),
                It.IsAny<RenderPosition>()))
            .Returns((string text, Chat? _, Agent? _, bool _, RenderPosition _) =>
                new MarkupString(WebUtility.HtmlEncode(text ?? string.Empty)));

        var loc = new Mock<ILocService>();
        loc.SetupGet(l => l.CurrentCulture).Returns("zh-CN");
        loc.SetupGet(l => l.SupportedCultures).Returns(["zh-CN"]);
        loc.Setup(l => l[It.IsAny<string>()]).Returns<string>(key => key);
        loc.Setup(l => l.Format(It.IsAny<string>(), It.IsAny<object[]>()))
            .Returns<string, object[]>((key, args) => string.Format(key, args));

        var kv = new Mock<IKVDataService>();
        kv.Setup(k => k.Read(It.IsAny<string>(), It.IsAny<string>())).Returns((string?)null);
        configureKv?.Invoke(kv);

        var images = new Mock<IImageAttachmentService>();
        images.Setup(i => i.GetDisplayUrl(It.IsAny<MessageImage>())).Returns("/userimages/rendered.png");

        // 外壳在"停止前确认"里会查询待回答交互；这些渲染用例里没有交互
        var interactions = new Mock<IToolInteractionService>();
        interactions.Setup(i => i.GetPending(It.IsAny<Guid>())).Returns(Array.Empty<ToolInteractionPending>());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(display.Object);
        services.AddSingleton(loc.Object);
        services.AddSingleton(kv.Object);
        services.AddSingleton(images.Object);
        services.AddSingleton(interactions.Object);
        services.AddSingleton(Mock.Of<IMessageStoreService>());
        services.AddSingleton(Mock.Of<IPopupService>());
        services.AddSingleton(jsRuntime ?? Mock.Of<IJSRuntime>());
        if (standardViewLogger != null)
            services.AddSingleton(standardViewLogger);
        if (chatViewShellLogger != null)
            services.AddSingleton(chatViewShellLogger);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// 模拟静态预渲染阶段的 JS 运行时：此时任何互操作调用都会像 Blazor Server 一样抛出异常。
    /// </summary>
    private sealed class StaticPrerenderJSRuntime : IJSRuntime
    {
        public List<string> Invocations { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw CreateInteropException(identifier);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw CreateInteropException(identifier);

        private InvalidOperationException CreateInteropException(string identifier)
        {
            Invocations.Add(identifier);
            return new InvalidOperationException(
                $"JavaScript interop call '{identifier}' cannot be issued while the component is being statically rendered.");
        }
    }

    private static int CountOccurrences(string html, string needle)
    {
        int count = 0, index = 0;
        while ((index = html.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    [Fact]
    public async Task StandardChatView_RendersOneBubblePerMessage()
    {
        var html = await RenderAsync<StandardChatView>(BuildContext(BuildToolLoopChat()));

        CountOccurrences(html, "chat-msg chat-msg-user").Should().Be(1);
        CountOccurrences(html, "chat-msg chat-msg-ai").Should().Be(3);
        CountOccurrences(html, "chat-msg chat-msg-tool").Should().Be(2);
        html.Should().NotContain("chat-turn");
        html.Should().NotContain("chat-activity");

        html.Should().Contain("final answer");
        html.Should().Contain("TestAgent");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_MergesToolLoopIntoOneBubbleWithCollapsedActivity()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildToolLoopChat(), viewConfig: AggregatedViewConfig()));

        // 用户消息仍然独立显示，整个工具调用循环合并为一个回合气泡
        CountOccurrences(html, "chat-msg chat-msg-user").Should().Be(1);
        CountOccurrences(html, "chat-turn\"").Should().Be(1);

        // 连续两个无输出步骤合并为一块默认折叠的工具活动
        CountOccurrences(html, "<details class=\"chat-activity\">").Should().Be(1);
        html.Should().Contain("chatview.agg.tool_activity");
        html.Should().Contain("read_file");
        html.Should().Contain("grep");

        // 最终回答与工具内容都仍然渲染出来（折叠只影响展示，不丢内容）
        html.Should().Contain("final answer");
        html.Should().Contain("file body");

        // 回合提供整块级操作（合并气泡不能吞掉重新生成 / 复制 / 删除）
        CountOccurrences(html, "data-tip=\"chatview.agg.regenerate\"").Should().Be(1);
        CountOccurrences(html, "data-tip=\"chatview.agg.copy_turn\"").Should().Be(1);
        CountOccurrences(html, "data-tip=\"chatview.agg.delete_turn\"").Should().Be(1);
        // 分段内的紧凑操作条不再重复提供重新生成
        html.Should().NotContain("BUTTON_REGENERATE");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_KeepsActivityOpenWhileTheTurnIsActive()
    {
        // 工具执行 / 后处理 / 等待用户回答期间，单条消息已经结束生成（全部为 Completed），
        // 但整个回合仍在进行；活动块必须保持展开，否则每轮工具调用结束都会把它收起来。
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildToolLoopChat(), isGenerating: true, viewConfig: AggregatedViewConfig()));

        CountOccurrences(html, "<details class=\"chat-activity\" open>").Should().Be(1);
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_OnlyTheActiveTurnKeepsItsActivityOpen()
    {
        // 两个已完成的历史回合：生成中的只有最后一个回合，前面的历史回合仍默认折叠。
        var chat = BuildChat(
            UserMessage("first"),
            AssistantMessage("", ("c1", "read_file")),
            ToolResultMessage("body one", "c1"),
            AssistantMessage("answer one"),
            UserMessage("second"),
            AssistantMessage("", ("c2", "grep")),
            ToolResultMessage("body two", "c2"),
            AssistantMessage("answer two"));

        var html = await RenderAsync<StandardChatView>(
            BuildContext(chat, isGenerating: true, viewConfig: AggregatedViewConfig()));

        CountOccurrences(html, "<details class=\"chat-activity\">").Should().Be(1);
        CountOccurrences(html, "<details class=\"chat-activity\" open>").Should().Be(1);
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_MovesToolCallsOfATextMessageIntoTheActivityBelow()
    {
        // mes1{正文 + 工具调用} mes2{工具结果} mes3{工具调用} mes4{工具结果} mes5{正文}
        var chat = BuildChat(
            UserMessage("ask"),
            AssistantMessage("let me check", ("c1", "read_file")),
            ToolResultMessage("file body", "c1"),
            AssistantMessage("", ("c2", "grep")),
            ToolResultMessage("grep body", "c2"),
            AssistantMessage("final answer"));

        var html = await RenderAsync<StandardChatView>(
            BuildContext(chat, viewConfig: AggregatedViewConfig()));

        CountOccurrences(html, "chat-turn\"").Should().Be(1);
        CountOccurrences(html, "<details class=\"chat-activity\">").Should().Be(1);

        // 同一条消息的正文只渲染一次：一次在正文块里，活动块里只剩它的工具调用
        CountOccurrences(html, "let me check").Should().Be(1);
        CountOccurrences(html, "final answer").Should().Be(1);

        // 排版顺序：mes1 的正文 → 工具调用活动（含 mes1 自己的调用）→ 最终回答
        int textIndex = html.IndexOf("let me check", StringComparison.Ordinal);
        int activityIndex = html.IndexOf("<details class=\"chat-activity\"", StringComparison.Ordinal);
        int answerIndex = html.IndexOf("final answer", StringComparison.Ordinal);

        textIndex.Should().BeGreaterThanOrEqualTo(0);
        activityIndex.Should().BeGreaterThan(textIndex);
        answerIndex.Should().BeGreaterThan(activityIndex);

        // 工具调用的参数只在活动块内出现，正文气泡不再内联
        html.IndexOf("<summary class=\"tc-summary\">", StringComparison.Ordinal).Should().BeGreaterThan(activityIndex);
        html.IndexOf("read_file", StringComparison.Ordinal).Should().BeGreaterThan(activityIndex);
        html.IndexOf("grep", StringComparison.Ordinal).Should().BeGreaterThan(activityIndex);
    }

    [Fact]
    public async Task ChatViewShell_ShowsChatTitleWithRenameAffordanceInTopbar()
    {
        var chat = BuildChat(UserMessage("hi"));
        chat.Name = "My Chat";

        var html = await RenderAsync<StandardChatView>(BuildContext(chat));

        html.Should().Contain("class=\"chat-title\"");
        html.Should().Contain("My Chat");
        // 悬停提示即「重命名对话」，说明标题是可点击的重命名入口
        html.Should().Contain("title=\"chat.rename\"");

        // 未进入编辑态时不应渲染编辑框（内联样式里的同名选择器不算）
        html.Should().NotContain("class=\"chat-title-input\"");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_ShowsChatTitleInTopbar()
    {
        var chat = BuildChat(UserMessage("ask"), AssistantMessage("answer"));
        chat.Name = "Aggregated Chat";

        var html = await RenderAsync<StandardChatView>(
            BuildContext(chat, viewConfig: AggregatedViewConfig()));

        html.Should().Contain("Aggregated Chat");
    }

    [Fact]
    public async Task StandardChatView_RendersImageDropTargetAndAttachInput()
    {
        var html = await RenderAsync<StandardChatView>(BuildContext(BuildChat(UserMessage("hi"))));

        // 拖入图像的投放提示层（显示状态由 JS 切换 class 控制），以及点选 / 拖入 / 粘贴共用的 file input
        html.Should().Contain("<div class=\"chat-drop-overlay\"");
        html.Should().Contain("chat.drop_image_hint");
        html.Should().Contain("accept=\"image/png,image/jpeg,image/webp,image/gif\"");
        html.Should().Contain("type=\"file\"");
    }

    [Fact]
    public async Task StandardChatView_RendersEveryAttachedImage()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessageWithImages("look at these", 2), AssistantMessage("nice"))));

        CountOccurrences(html, "class=\"chat-msg-image\"").Should().Be(2);
        CountOccurrences(html, "/userimages/rendered.png").Should().Be(2);
        html.Should().Contain("look at these");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_RendersAttachedImagesOfUserMessages()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(
                BuildChat(UserMessageWithImages("look at this", 1), AssistantMessage("nice")),
                viewConfig: AggregatedViewConfig()));

        CountOccurrences(html, "class=\"chat-msg-image\"").Should().Be(1);
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_SplitsOnUserMessages()
    {
        var chat = BuildChat(
            UserMessage("first"),
            AssistantMessage("answer one"),
            UserMessage("second"),
            AssistantMessage("answer two"));

        var html = await RenderAsync<StandardChatView>(
            BuildContext(chat, viewConfig: AggregatedViewConfig()));

        CountOccurrences(html, "chat-msg chat-msg-user").Should().Be(2);
        CountOccurrences(html, "chat-turn\"").Should().Be(2);
        CountOccurrences(html, "<details class=\"chat-activity\">").Should().Be(0);
    }

    [Fact]
    public async Task StandardChatView_RendersSystemMessageWithDedicatedStyle()
    {
        var system = new Message
        {
            sender = Sender.System,
            timestamp = DateTime.Now,
            Content = "archived by system"
        };

        var html = await RenderAsync<StandardChatView>(BuildContext(BuildChat(system)));

        html.Should().Contain("chat-msg chat-msg-system");
        html.Should().Contain("msg.system");
        CountOccurrences(html, "chat-msg chat-msg-ai").Should().Be(0);
        html.Should().NotContain("chat-msg-streaming");
    }

    [Fact]
    public async Task StandardChatView_MessageActionsUseIconsWithHoverTooltips()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), AssistantMessage("answer"))));

        html.Should().Contain("data-tip=\"BUTTON_COPY\"");
        html.Should().Contain("data-tip=\"BUTTON_EDIT\"");
        html.Should().Contain("data-tip=\"chatview.action.delete_tip\"");
        html.Should().Contain("data-tip=\"BUTTON_REGENERATE\"");
        html.Should().Contain("class=\"bi bi-copy\"");
        html.Should().Contain("class=\"bi bi-pencil\"");
        html.Should().Contain("class=\"bi bi-trash\"");
        html.Should().Contain("class=\"bi bi-arrow-clockwise\"");
        // 图标按钮不再把动作文字直接铺在控制条里
        html.Should().NotContain(">BUTTON_COPY<");
        html.Should().NotContain(">BUTTON_EDIT<");
        html.Should().NotContain(">BUTTON_DELETE<");
    }

    [Fact]
    public async Task StandardChatView_RendersOnlyActiveBranchAndShowsSiblingCount()
    {
        var chat = new Chat { Name = "chat" };
        var user = UserMessage("ask");
        var oldAi = AssistantMessage("OLD-BRANCH");
        var oldFollowUp = UserMessage("OLD-FOLLOW-UP");
        chat.AddMessage(user);
        chat.AddMessage(oldAi);
        chat.AddMessage(oldFollowUp);
        var newAi = AssistantMessage("NEW-BRANCH");
        chat.AddBranch(oldAi, newAi);

        var html = await RenderAsync<StandardChatView>(BuildContext(chat));

        html.Should().Contain("NEW-BRANCH");
        html.Should().NotContain("OLD-BRANCH");
        html.Should().NotContain("OLD-FOLLOW-UP");
        html.Should().Contain("2/2");
    }

    [Fact]
    public async Task ChatViewShell_KeepsMessageMinimumWidthAndHeaderRoom()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), AssistantMessage("short reply"))));

        // 短消息不再收缩到控制条宽度以下，页头有间隔且发送者名称可省略
        html.Should().Contain("min-width: min(360px, 100%)");
        html.Should().Contain("min-width: min(240px, 100%)");
        html.Should().Contain("gap: var(--su-space-3)");
        html.Should().Contain("chat-msg-sender-name");
        html.Should().Contain("flex-shrink: 0");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_RendersSystemMessageWithDedicatedStyle()
    {
        var system = new Message
        {
            sender = Sender.System,
            timestamp = DateTime.Now,
            Content = "archived by system"
        };

        var html = await RenderAsync<StandardChatView>(
            BuildContext(
                BuildChat(UserMessage("ask"), AssistantMessage("answer"), system),
                viewConfig: AggregatedViewConfig()));

        html.Should().Contain("chat-msg chat-msg-system");
        html.Should().Contain("msg.system");
    }

    private static Message StreamingAssistant(MessageGenerationTarget target, bool includeContent = true)
    {
        var message = new Message
        {
            sender = Sender.AI,
            timestamp = DateTime.Now,
            Content = includeContent ? "streaming content" : "",
            Thinking = "streaming thinking",
            ToolCalls = [new ToolCall { id = "c1", name = "read_file", arguments = "{\"path\":\"a\"}" }]
        };
        message.GenerationState = MessageGenerationState.Generating;
        message.GenerationTarget = target;
        return message;
    }

    [Theory]
    [InlineData(MessageGenerationTarget.Thinking)]
    [InlineData(MessageGenerationTarget.Content)]
    [InlineData(MessageGenerationTarget.ToolCall)]
    public async Task StandardChatView_StreamingAnimationFollowsTheActiveTarget(MessageGenerationTarget target)
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), StreamingAssistant(target))));

        // 旧的独立光标 / 文字标签不再出现
        html.Should().NotContain("chat-msg-cursor");
        html.Should().NotContain("chat-msg-streaming");
        html.Should().NotContain("msg.streaming");
        html.Should().Contain("aria-busy=\"true\"");

        // 扫光带只保留给工具调用；思维链与正文不再使用扫光带
        html.Should().NotContain("chat-msg-thinking-body chat-stream-target");
        html.Should().NotContain("chat-msg-body chat-stream-target");
        switch (target)
        {
            case MessageGenerationTarget.Thinking:
                CountOccurrences(html, "chat-stream-target\"").Should().Be(0);
                html.Should().Contain("chat-msg-thinking is-streaming");
                html.Should().Contain("class=\"chat-stream-wave\"");
                html.Should().NotContain("class=\"chat-stream-wave chat-stream-tail\"");
                break;
            case MessageGenerationTarget.Content:
                CountOccurrences(html, "chat-stream-target\"").Should().Be(0);
                html.Should().Contain("msg.thinking_done");
                // 正文末尾保留一组收敛的波点作为生产中提示
                html.Should().Contain("class=\"chat-stream-wave chat-stream-tail\"");
                break;
            case MessageGenerationTarget.ToolCall:
                CountOccurrences(html, "chat-stream-target\"").Should().Be(1);
                html.Should().Contain("toolcalls chat-stream-target");
                html.Should().Contain("tc-item is-streaming");
                html.Should().NotContain("class=\"chat-stream-wave chat-stream-tail\"");
                break;
        }
    }

    [Fact]
    public async Task StandardChatView_FirstDeltaNotYetArrived_UsesPendingAnimationOnly()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), StreamingAssistant(MessageGenerationTarget.None, includeContent: false))));

        html.Should().Contain("chat-msg-pending\"");
        html.Should().Contain("aria-busy=\"true\"");
        html.Should().NotContain("chat-stream-target\"");
        html.Should().NotContain("class=\"chat-stream-wave chat-stream-tail\"");
        html.Should().NotContain("chat-msg-cursor");
    }

    [Fact]
    public async Task StandardChatView_PostProcessingDoesNotShowTargetAnimation()
    {
        var message = StreamingAssistant(MessageGenerationTarget.Content);
        message.GenerationState = MessageGenerationState.PostProcessing;

        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), message)));

        // 进入后处理会清空目标，正文已定型，不再播放目标动画
        message.GenerationTarget.Should().Be(MessageGenerationTarget.None);
        html.Should().NotContain("chat-msg-pending\"");
        html.Should().NotContain("chat-stream-target\"");
        html.Should().NotContain("class=\"chat-stream-wave chat-stream-tail\"");
        html.Should().NotContain("chat-msg-cursor");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_StreamingToolCallAnimatesActivityInsteadOfLegacyIndicator()
    {
        var message = StreamingAssistant(MessageGenerationTarget.ToolCall, includeContent: false);
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), message), isGenerating: true,
                viewConfig: AggregatedViewConfig()));

        html.Should().NotContain("chat-msg-cursor");
        html.Should().NotContain("chat-msg-streaming");
        html.Should().NotContain("msg.streaming");
        html.Should().Contain("chat-activity is-streaming");
        html.Should().Contain("class=\"chat-stream-wave\"");
        html.Should().Contain("toolcalls chat-stream-target");

        // 回合仍在生成时，整块的重新生成应保持隐藏（避免中途触发）
        html.Should().NotContain("chatview.agg.regenerate");
    }

    [Fact]
    public async Task StandardChatView_ProfileOptions_ControlDefaultExpansion()
    {
        var message = AssistantMessage("answer", ("c1", "read_file"));
        message.Thinking = "thinking body";
        var chat = BuildChat(UserMessage("ask"), message, ToolResultMessage("file body", "c1"));

        var collapsed = await RenderAsync<StandardChatView>(BuildContext(chat));
        collapsed.Should().Contain("<details class=\"chat-msg-thinking\">");
        collapsed.Should().Contain("<details class=\"chat-msg-tool-result\">");
        collapsed.Should().Contain("<details class=\"tc-item\">");

        var expandedConfig = new StandardChatViewConfig
        {
            ThinkingExpandedByDefault = true,
            ToolCallExpandedByDefault = true,
            ToolResultExpandedByDefault = true,
            ToolCallDisplayMode = StandardToolCallDisplayMode.Normal
        };
        var expanded = await RenderAsync<StandardChatView>(
            BuildContext(chat, viewConfig: expandedConfig));
        expanded.Should().Contain("<details class=\"chat-msg-thinking\" open>");
        expanded.Should().Contain("<details class=\"chat-msg-tool-result\" open>");
        expanded.Should().Contain("<details class=\"tc-item\" open>");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_DefaultExpansionOptionOpensHistoricalActivity()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildToolLoopChat(), viewConfig: AggregatedViewConfig(expandToolCalls: true)));

        CountOccurrences(html, "<details class=\"chat-activity\" open>").Should().Be(1);
        html.Should().Contain("final answer");
    }

    [Fact]
    public async Task StandardChatView_DefaultAppearance_IsFlatAiWithoutUserNameButKeepsActions()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("hello"), AssistantMessage("answer"))),
            configureKv: kv => kv.Setup(k => k.Read("User", "username")).Returns("Alice"));

        html.Should().Contain("class=\"chat-page chatview-standard chatview-ai-flat\"");
        html.Should().Contain(".chatview-standard.chatview-ai-flat .chat-msg-ai");
        html.Should().Contain("background: transparent;");
        // 昵称被隐藏，但助手名称、分支与消息操作都不受影响。
        html.Should().NotContain(">Alice</span>");
        html.Should().Contain(">TestAgent</span>");
        html.Should().Contain("data-tip=\"BUTTON_EDIT\"");
        html.Should().Contain("data-tip=\"BUTTON_COPY\"");
    }

    [Fact]
    public async Task StandardChatView_ProfileOptions_ControlAiBubbleAndUserNameDisplay()
    {
        var config = new StandardChatViewConfig
        {
            AiBubbleEnabled = true,
            ShowUserName = true
        };
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("hello"), AssistantMessage("answer")), viewConfig: config),
            configureKv: kv => kv.Setup(k => k.Read("User", "username")).Returns("Alice"));

        html.Should().Contain("class=\"chat-page chatview-standard chatview-ai-bubble\"");
        html.Should().NotContain("class=\"chat-page chatview-standard chatview-ai-flat\"");
        html.Should().Contain(">Alice</span>");
        html.Should().Contain(">TestAgent</span>");
    }

    [Fact]
    public async Task StandardChatView_AggregatedToolCalls_FollowsAiBubbleAndUserNameOptions()
    {
        var defaultHtml = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("first"), AssistantMessage("answer")), viewConfig: AggregatedViewConfig()));
        defaultHtml.Should().Contain("class=\"chat-page chatview-standard chatview-aggregated chatview-ai-flat\"");

        var configured = AggregatedViewConfig();
        configured.AiBubbleEnabled = true;
        var bubbleHtml = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("first"), AssistantMessage("answer")), viewConfig: configured));
        bubbleHtml.Should().Contain("class=\"chat-page chatview-standard chatview-aggregated chatview-ai-bubble\"");
        bubbleHtml.Should().NotContain("class=\"chat-page chatview-standard chatview-aggregated chatview-ai-flat\"");
    }

    [Fact]
    public async Task StandardChatView_ShowAgentNameOption_IsIndependentFromUserNameInNormalMode()
    {
        var config = new StandardChatViewConfig
        {
            ShowUserName = true,
            ShowAgentName = false
        };
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("hello"), AssistantMessage("answer")), viewConfig: config),
            configureKv: kv => kv.Setup(k => k.Read("User", "username")).Returns("Alice"));

        // 关闭 Agent 名只隐藏助手标签；用户名开关独立生效，操作条保持不变。
        html.Should().Contain(">Alice</span>");
        html.Should().NotContain("class=\"chat-msg-sender-name\">TestAgent</span>");
        html.Should().Contain("data-tip=\"BUTTON_EDIT\"");
        html.Should().Contain("data-tip=\"BUTTON_COPY\"");
    }

    [Fact]
    public async Task StandardChatView_ShowAgentNameOption_HidesAggregatedTurnAgentLabel()
    {
        var visible = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("first"), AssistantMessage("answer")), viewConfig: AggregatedViewConfig()));
        CountOccurrences(visible, "class=\"chat-msg-sender-name\">TestAgent</span>").Should().Be(1);

        var hiddenConfig = AggregatedViewConfig();
        hiddenConfig.ShowUserName = true;
        hiddenConfig.ShowAgentName = false;
        var hidden = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("first"), AssistantMessage("answer")), viewConfig: hiddenConfig),
            configureKv: kv => kv.Setup(k => k.Read("User", "username")).Returns("Alice"));

        CountOccurrences(hidden, "class=\"chat-msg-sender-name\">TestAgent</span>").Should().Be(0);
        hidden.Should().Contain(">Alice</span>");
        hidden.Should().Contain("data-tip=\"chatview.agg.copy_turn\"");
        hidden.Should().Contain("data-tip=\"chatview.agg.delete_turn\"");
    }

    [Fact]
    public async Task StandardChatView_RendersResizableCentralColumnWithAccessibleHandles()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), AssistantMessage("short reply"))));

        // 默认宽度同时约束消息区与输入区，并由两个手柄对称调整。
        html.Should().Contain("--chat-content-width: 960px");
        html.Should().Contain("max-width: min(var(--chat-content-width, 768px), 100%)");
        CountOccurrences(html, "class=\"chat-width-handle chat-width-handle-").Should().Be(2);
        CountOccurrences(html, "role=\"separator\"").Should().Be(2);
        CountOccurrences(html, "aria-orientation=\"vertical\"").Should().Be(2);
        CountOccurrences(html, "aria-valuemin=\"480\"").Should().Be(2);
        CountOccurrences(html, "aria-valuemax=\"1600\"").Should().Be(2);
        CountOccurrences(html, "aria-valuenow=\"960\"").Should().Be(2);
        html.Should().Contain("class=\"chat-width-handle chat-width-handle-left\"");
        html.Should().Contain("class=\"chat-width-handle chat-width-handle-right\"");
        html.Should().Contain("data-chat-resize=\"left\"");
        html.Should().Contain("data-chat-resize=\"right\"");
        CountOccurrences(html, "title=\"chat.content_resize_hint\"").Should().Be(2);

        // 手柄常态不可见，只在悬停命中、键盘聚焦或拖拽期间显现；触屏保留低透明度入口。
        html.Should().MatchRegex(@"\.chat-width-handle\s*\{[^}]*opacity:\s*0;");
        html.Should().Contain(".chat-width-handle:hover,");
        html.Should().Contain(".chat-width-handle:focus-visible,");
        html.Should().Contain(".chat-width-handle.is-dragging {");
        html.Should().NotContain(".chat-stage:hover .chat-width-handle");
        html.Should().Contain("@media (hover: none)");
        html.Should().Contain(".chat-width-handle { opacity: 0.4; }");
    }

    [Fact]
    public async Task StandardChatView_RestoresPersistedContentWidth()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), AssistantMessage("reply"))),
            configureKv: kv => kv
                .Setup(k => k.Read(ChatContentWidth.SpaceId, ChatContentWidth.Key))
                .Returns("1180"));

        html.Should().Contain("--chat-content-width: 1180px");
        CountOccurrences(html, "aria-valuenow=\"1180\"").Should().Be(2);
    }

    [Fact]
    public async Task StandardChatView_InvalidPersistedContentWidth_FallsBackAndLogsWarning()
    {
        var logger = new Mock<ILogger<StandardChatView>>();
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), AssistantMessage("reply"))),
            configureKv: kv => kv
                .Setup(k => k.Read(ChatContentWidth.SpaceId, ChatContentWidth.Key))
                .Returns("99999"),
            standardViewLogger: logger.Object);

        html.Should().Contain("--chat-content-width: 960px");
        CountOccurrences(html, "aria-valuenow=\"960\"").Should().Be(2);
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("Ignored invalid persisted content width")),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task ChatViewShell_RendersScrollableTableStylesWithRowDividers()
    {
        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("ask"), AssistantMessage("| a | b |"))));

        html.Should().Contain(".chat-table-scroll > table");
        html.Should().Contain("min-width: 150px");
        html.Should().Contain("border-bottom: var(--su-border-size) solid var(--su-border-0)");
        html.Should().Contain("table tbody tr:nth-child(even) td");
        html.Should().Contain("table tbody tr:hover td");
    }

    [Fact]
    public async Task ChatViewShell_StaticPrerenderDisposal_DoesNotInvokeJsInteropOrLogCleanupFailure()
    {
        var jsRuntime = new StaticPrerenderJSRuntime();
        var shellLogger = new Mock<ILogger<ChatViewShell>>();

        var html = await RenderAsync<StandardChatView>(
            BuildContext(BuildChat(UserMessage("hello"))),
            jsRuntime: jsRuntime,
            chatViewShellLogger: shellLogger.Object);

        html.Should().Contain("chat-page");
        jsRuntime.Invocations.Should().BeEmpty(
            "static prerender never runs OnAfterRenderAsync, so there are no JS listeners to detach");
        shellLogger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }
}
