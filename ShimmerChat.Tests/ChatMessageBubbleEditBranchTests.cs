using System.Net;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ShimmerChatBuiltin.ChatView.Common;
using ShimmerChatLib;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 消息气泡的编辑功能：原有“保存”仍就地修改消息；
/// 新增的“保存为新分支”把编辑草稿交给宿主创建同级分支，失败时提示用户并保留草稿。
/// </summary>
public class ChatMessageBubbleEditBranchTests
{
    private static Message UserMessage(string content) => new()
    {
        sender = Sender.User,
        timestamp = DateTime.Now,
        Content = content
    };

    private static Chat BuildChat(params Message[] messages)
    {
        var chat = new Chat { Name = "chat" };
        foreach (var message in messages)
            chat.AddMessage(message);
        return chat;
    }

    private static ChatViewContext BuildContext(
        Chat chat,
        Func<Message, string, string?, Task<MessageEditResult>>? saveAsBranch = null,
        bool isGenerating = false,
        Action? markDirty = null) => new()
    {
        Chat = chat,
        Agent = Agent.Create("TestAgent", "intro"),
        Profile = new ChatViewProfile { Id = ChatViewProfile.DefaultId, Name = "Default", BaseViewId = "standard" },
        Config = new EmptyChatViewConfig(),
        IsGenerating = () => isGenerating,
        GenerationPhase = () => null,
        SendAsync = _ => Task.CompletedTask,
        SendWithImagesAsync = (_, _) => Task.CompletedTask,
        StopGenerationAsync = () => Task.CompletedTask,
        DeleteMessageAsync = _ => Task.CompletedTask,
        DeleteMessagesFromAsync = _ => Task.CompletedTask,
        RegenerateFromAsync = _ => Task.CompletedTask,
        SelectBranchAsync = _ => Task.CompletedTask,
        SaveEditAsBranchAsync = saveAsBranch,
        ContinueFromAsync = _ => Task.CompletedTask,
        RenameAsync = _ => Task.FromResult(true),
        MarkDirty = markDirty ?? (() => { }),
        RequestRefreshAsync = () => Task.CompletedTask,
        NavigateBackAsync = () => Task.CompletedTask
    };

    private sealed record Harness(
        BunitContext Context,
        IRenderedComponent<ChatMessageBubble> Cut,
        Mock<IPopupService> Popup,
        Mock<IMessageStoreService> Store);

    private static Harness RenderBubble(ChatViewContext context, Message message)
    {
        var ctx = new BunitContext();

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

        var images = new Mock<IImageAttachmentService>();
        images.Setup(i => i.GetDisplayUrl(It.IsAny<MessageImage>())).Returns("/userimages/rendered.png");

        var popup = new Mock<IPopupService>();
        var store = new Mock<IMessageStoreService>();

        ctx.Services.AddLogging();
        ctx.Services.AddSingleton(display.Object);
        ctx.Services.AddSingleton(loc.Object);
        ctx.Services.AddSingleton(kv.Object);
        ctx.Services.AddSingleton(images.Object);
        ctx.Services.AddSingleton(popup.Object);
        ctx.Services.AddSingleton(store.Object);
        ctx.Services.AddSingleton(Mock.Of<IJSRuntime>());

        var cut = ctx.Render<ChatMessageBubble>(ps => ps
            .Add(p => p.Context, context)
            .Add(p => p.message, message));

        return new Harness(ctx, cut, popup, store);
    }

    private static void EnterEditMode(IRenderedComponent<ChatMessageBubble> cut)
    {
        var editButton = cut.FindAll("button").Single(button => button.QuerySelector("i.bi-pencil") != null);
        editButton.Click();
        cut.Find(".chat-msg-edit").Should().NotBeNull();
    }

    private static void FillDraft(IRenderedComponent<ChatMessageBubble> cut, string thinking, string content)
    {
        cut.FindAll(".chat-msg-edit textarea").Should().HaveCount(2);
        // 每次触发 change 都会重渲染，旧元素引用随之失效，必须重新查询 DOM。
        cut.FindAll(".chat-msg-edit textarea")[0].Change(thinking);
        cut.FindAll(".chat-msg-edit textarea")[1].Change(content);
    }

    private static AngleSharp.Dom.IElement FindSaveAsBranchButton(IRenderedComponent<ChatMessageBubble> cut)
        => cut.FindAll(".chat-msg-edit button")
            .Single(button => button.TextContent.Contains("chatview.action.save_as_branch", StringComparison.Ordinal));

    [Fact]
    public void SaveAsNewBranch_PassesDraftToHost_ThenLeavesEditMode()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        Message? receivedMessage = null;
        string? receivedContent = null;
        string? receivedThinking = null;
        var saveAsBranch = new Func<Message, string, string?, Task<MessageEditResult>>((source, content, thinking) =>
        {
            receivedMessage = source;
            receivedContent = content;
            receivedThinking = thinking;
            return Task.FromResult(MessageEditResult.Ok(new Message
            {
                sender = Sender.User,
                timestamp = DateTime.Now,
                Content = content
            }));
        });

        var harness = RenderBubble(BuildContext(chat, saveAsBranch), message);
        using var _ = harness.Context;

        EnterEditMode(harness.Cut);
        FillDraft(harness.Cut, "new thinking", "new content");
        FindSaveAsBranchButton(harness.Cut).Click();

        receivedMessage.Should().BeSameAs(message);
        receivedContent.Should().Be("new content");
        receivedThinking.Should().Be("new thinking");

        // 草稿只交给宿主创建新分支；界面不得先改掉原消息
        message.Content.Should().Be("original");
        message.Thinking.Should().BeNull();
        harness.Cut.FindAll(".chat-msg-edit").Should().BeEmpty();
        harness.Popup.Verify(
            p => p.ShowAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public void SaveAsNewBranch_Failure_ShowsErrorAndKeepsEditDraft()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        string? receivedContent = null;
        string? receivedThinking = null;
        var saveAsBranch = new Func<Message, string, string?, Task<MessageEditResult>>((_, content, thinking) =>
        {
            receivedContent = content;
            receivedThinking = thinking;
            return Task.FromResult(MessageEditResult.Fail(
                MessageEditErrorCodes.StorageFailure, "storage write failed"));
        });

        var harness = RenderBubble(BuildContext(chat, saveAsBranch), message);
        using var _ = harness.Context;

        EnterEditMode(harness.Cut);
        FillDraft(harness.Cut, "new thinking", "new content");
        FindSaveAsBranchButton(harness.Cut).Click();

        harness.Cut.FindAll(".chat-msg-edit").Should().NotBeEmpty();
        receivedContent.Should().Be("new content");
        receivedThinking.Should().Be("new thinking");
        message.Content.Should().Be("original");
        harness.Popup.Verify(
            p => p.ShowAsync("storage write failed", "chat.edit_failed_title", false), Times.Once);
    }

    [Fact]
    public void SaveAsNewBranch_HostThrows_ShowsGenericErrorAndKeepsEditMode()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var saveAsBranch = new Func<Message, string, string?, Task<MessageEditResult>>((_, _, _) =>
            throw new InvalidOperationException("host contract violated"));

        var harness = RenderBubble(BuildContext(chat, saveAsBranch), message);
        using var _ = harness.Context;

        EnterEditMode(harness.Cut);
        FillDraft(harness.Cut, "new thinking", "new content");
        FindSaveAsBranchButton(harness.Cut).Click();

        harness.Cut.FindAll(".chat-msg-edit").Should().NotBeEmpty();
        message.Content.Should().Be("original");
        harness.Popup.Verify(
            p => p.ShowAsync("chat.edit_failed_generic", "chat.edit_failed_title", false), Times.Once);
    }

    [Fact]
    public void SaveAsNewBranch_IsDisabledWhileGenerating()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var called = false;
        var saveAsBranch = new Func<Message, string, string?, Task<MessageEditResult>>((_, _, _) =>
        {
            called = true;
            return Task.FromResult(MessageEditResult.Ok(message));
        });

        var harness = RenderBubble(BuildContext(chat, saveAsBranch, isGenerating: true), message);
        using var _ = harness.Context;

        EnterEditMode(harness.Cut);
        var button = FindSaveAsBranchButton(harness.Cut);
        button.HasAttribute("disabled").Should().BeTrue();
        called.Should().BeFalse();
    }

    [Fact]
    public void SaveAsNewBranch_IsHiddenWhenHostDoesNotProvideCapability()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);

        var harness = RenderBubble(BuildContext(chat, saveAsBranch: null), message);
        using var _ = harness.Context;

        EnterEditMode(harness.Cut);
        harness.Cut.FindAll(".chat-msg-edit button")
            .Should().NotContain(button => button.TextContent.Contains("chatview.action.save_as_branch", StringComparison.Ordinal));
        // 原有保存入口不受影响
        harness.Cut.FindAll(".chat-msg-edit button")
            .Should().Contain(button => button.TextContent.Contains("BUTTON_SAVE", StringComparison.Ordinal));
    }

    [Fact]
    public void OriginalSave_StillEditsMessageInPlaceAndPersists()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var dirty = false;
        var harness = RenderBubble(BuildContext(chat, markDirty: () => dirty = true), message);
        using var _ = harness.Context;

        EnterEditMode(harness.Cut);
        FillDraft(harness.Cut, "new thinking", "new content");
        harness.Cut.FindAll(".chat-msg-edit button")
            .Single(button => button.TextContent.Contains("BUTTON_SAVE", StringComparison.Ordinal))
            .Click();

        message.Content.Should().Be("new content");
        message.Thinking.Should().Be("new thinking");
        dirty.Should().BeTrue();
        harness.Cut.FindAll(".chat-msg-edit").Should().BeEmpty();
        harness.Store.Verify(m => m.InsertMessage(chat.Guid, message), Times.Once);
        harness.Store.Verify(m => m.UpdateMessage(chat.Guid, message), Times.Never);
    }
}
