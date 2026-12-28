using System.Net;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using SharperLLM.API;
using ShimmerChatBuiltin.ChatView.Common;
using ShimmerChatLib;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 高级消息编辑（图像、ToolCalls、Id、Metadata 等）的 UI 接线测试：
/// 原有简单编辑入口保持存在；高级编辑负责校验并把完整草稿交给宿主。
/// </summary>
public class ChatMessageAdvancedEditorTests
{
    private static Message UserMessage(string content) => new()
    {
        sender = Sender.User,
        timestamp = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Local),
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
        Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>? saveAdvanced = null,
        bool isGenerating = false) => new()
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
        SaveAdvancedEditAsync = saveAdvanced,
        ContinueFromAsync = _ => Task.CompletedTask,
        RenameAsync = _ => Task.FromResult(true),
        MarkDirty = () => { },
        RequestRefreshAsync = () => Task.CompletedTask,
        NavigateBackAsync = () => Task.CompletedTask
    };

    private sealed record Harness(
        BunitContext Context,
        IRenderedComponent<ChatMessageBubble> Cut,
        Mock<IPopupService> Popup);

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

        ctx.Services.AddLogging();
        ctx.Services.AddSingleton(display.Object);
        ctx.Services.AddSingleton(loc.Object);
        ctx.Services.AddSingleton(kv.Object);
        ctx.Services.AddSingleton(images.Object);
        ctx.Services.AddSingleton(popup.Object);
        ctx.Services.AddSingleton(Mock.Of<IMessageStoreService>());
        ctx.Services.AddSingleton(Mock.Of<IJSRuntime>());

        var cut = ctx.Render<ChatMessageBubble>(ps => ps
            .Add(p => p.Context, context)
            .Add(p => p.message, message));

        return new Harness(ctx, cut, popup);
    }

    private static void OpenAdvancedEditor(IRenderedComponent<ChatMessageBubble> cut)
    {
        var button = cut.FindAll("button").Single(b => b.QuerySelector("i.bi-sliders") != null);
        button.Click();
        cut.Find(".chat-msg-advanced-edit").Should().NotBeNull();
    }

    private static void SetField(IRenderedComponent<ChatMessageBubble> cut, string field, string value)
        => cut.Find($".chat-msg-advanced-edit [data-field='{field}']").Change(value);

    private static void ClickAction(IRenderedComponent<ChatMessageBubble> cut, string action)
        => cut.Find($".chat-msg-advanced-edit [data-action='{action}']").Click();

    private static MessageEditResult Ok(Message message) => MessageEditResult.Ok(message);

    [Fact]
    public void AdvancedEditButton_OpensEditor_AndCancelReturnsToDisplay()
    {
        var message = UserMessage("hello");
        var chat = BuildChat(message);
        var harness = RenderBubble(BuildContext(chat, (_, _, _) => Task.FromResult(Ok(message))), message);
        using var _ = harness.Context;

        // 原有编辑入口与新增高级编辑入口同时存在
        harness.Cut.FindAll("button").Should().Contain(b => b.QuerySelector("i.bi-pencil") != null);
        OpenAdvancedEditor(harness.Cut);

        ClickAction(harness.Cut, "cancel-advanced");

        harness.Cut.FindAll(".chat-msg-advanced-edit").Should().BeEmpty();
        harness.Cut.Markup.Should().Contain("hello");
    }

    [Fact]
    public void AdvancedEditor_Save_PassesAllEditedFieldsToHost()
    {
        var message = UserMessage("original");
        message.Thinking = "old thinking";
        message.ApiMessageId = "api-1";
        message.Metadata = new Dictionary<string, object> { ["m"] = "old" };
        message.CustomProperties = new Dictionary<string, object> { ["c"] = "old" };
        message.ProviderData = new Dictionary<string, string> { ["p"] = "old" };
        message.GenerationMetadata = new Dictionary<string, object> { ["g"] = "old" };
        message.ToolCalls =
        [
            new ToolCall { name = "oldtool", id = "oldcall", arguments = "{\"a\":1}", index = 0 }
        ];
        message.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        var chat = BuildChat(message);

        Message? capturedMessage = null;
        MessageEditDraft? capturedDraft = null;
        bool? capturedBranch = null;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, draft, asBranch) =>
        {
            capturedMessage = source;
            capturedDraft = draft;
            capturedBranch = asBranch;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        SetField(harness.Cut, "content", "new content");
        SetField(harness.Cut, "thinking", "new thinking");
        SetField(harness.Cut, "sender", Sender.ToolResult);
        SetField(harness.Cut, "apiMessageId", "api-2");
        SetField(harness.Cut, "metadata", "{\"m\":\"new\"}");
        SetField(harness.Cut, "customProperties", "{\"c\":\"new\"}");
        SetField(harness.Cut, "providerData", "{\"p\":\"new\"}");
        SetField(harness.Cut, "generationMetadata", "{\"g\":\"new\"}");
        SetField(harness.Cut, "tool-name", "newtool");
        SetField(harness.Cut, "tool-id", "newcall");
        SetField(harness.Cut, "tool-arguments", "{\"b\":2}");
        ClickAction(harness.Cut, "save-advanced");

        capturedMessage.Should().BeSameAs(message);
        capturedBranch.Should().BeFalse();
        capturedDraft.Should().NotBeNull();
        capturedDraft!.Content.Should().Be("new content");
        capturedDraft.Thinking.Should().Be("new thinking");
        capturedDraft.Sender.Should().Be(Sender.ToolResult);
        capturedDraft.ApiMessageId.Should().Be("api-2");
        capturedDraft.Metadata["m"].Should().Be("new");
        capturedDraft.CustomProperties!["c"].Should().Be("new");
        capturedDraft.ProviderData!["p"].Should().Be("new");
        capturedDraft.GenerationMetadata!["g"].Should().Be("new");
        capturedDraft.ToolCalls.Should().ContainSingle(call =>
            call.name == "newtool" && call.id == "newcall" && call.arguments == "{\"b\":2}");
        capturedDraft.Images.Should().ContainSingle(image => image.Base64 == "QUJD");

        // 保存成功后退出高级编辑态；界面未在宿主成功前改动原消息
        message.Content.Should().Be("original");
        harness.Cut.FindAll(".chat-msg-advanced-edit").Should().BeEmpty();
        harness.Popup.Verify(
            p => p.ShowAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public void AdvancedEditor_EditsImagesThroughImageListJson()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        MessageEditDraft? capturedDraft = null;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, draft, _) =>
        {
            capturedDraft = draft;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        harness.Cut.Find(".chat-msg-advanced-edit .ge-image-json-toggle").Click();
        harness.Cut.Find(".chat-msg-advanced-edit .ge-image-json-text")
            .Input("[{\"mimeType\":\"image/png\",\"base64\":\"QUJD\"}]");
        harness.Cut.FindAll(".chat-msg-advanced-edit .ge-image-json-actions button")
            .Single(button => button.TextContent.Contains("node_editor.image_json_apply", StringComparison.Ordinal))
            .Click();
        ClickAction(harness.Cut, "save-advanced");

        capturedDraft.Should().NotBeNull();
        capturedDraft!.Images.Should().ContainSingle(image =>
            image.MimeType == "image/png" && image.Base64 == "QUJD");
    }

    [Fact]
    public void AdvancedEditor_AddsToolCallAndSavesIt()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        MessageEditDraft? capturedDraft = null;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, draft, _) =>
        {
            capturedDraft = draft;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        harness.Cut.FindAll(".chat-msg-advanced-edit button")
            .Single(button => button.TextContent.Contains("chatview.advanced.add_tool_call", StringComparison.Ordinal))
            .Click();
        SetField(harness.Cut, "tool-name", "newtool");
        SetField(harness.Cut, "tool-id", "call-9");
        ClickAction(harness.Cut, "save-advanced");

        capturedDraft.Should().NotBeNull();
        capturedDraft!.ToolCalls.Should().ContainSingle(call =>
            call.name == "newtool" && call.id == "call-9" && call.arguments == "{}" && call.index == 0);
    }

    [Fact]
    public void AdvancedEditor_InvalidJson_ShowsErrorsAndDoesNotCallHost()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var called = false;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, _, _) =>
        {
            called = true;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        SetField(harness.Cut, "metadata", "{broken");
        ClickAction(harness.Cut, "save-advanced");

        called.Should().BeFalse();
        harness.Cut.Find(".chat-adv-errors").TextContent.Should().Contain("chatview.advanced.error_json");
        harness.Cut.Find(".chat-msg-advanced-edit").Should().NotBeNull();
    }

    [Fact]
    public void AdvancedEditor_DuplicateId_ShowsErrorAndDoesNotCallHost()
    {
        var first = UserMessage("first");
        var second = UserMessage("second");
        var chat = BuildChat(first, second);
        var called = false;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, _, _) =>
        {
            called = true;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), second);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        SetField(harness.Cut, "id", first.Id.ToString());
        ClickAction(harness.Cut, "save-advanced");

        called.Should().BeFalse();
        harness.Cut.Find(".chat-adv-errors").TextContent.Should().Contain("chatview.advanced.error_id_duplicate");
        harness.Cut.Find(".chat-msg-advanced-edit").Should().NotBeNull();
    }

    [Fact]
    public void AdvancedEditor_SaveAsNewBranch_PassesFlagAndIgnoresId()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        MessageEditDraft? capturedDraft = null;
        bool? capturedBranch = null;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, draft, asBranch) =>
        {
            capturedDraft = draft;
            capturedBranch = asBranch;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        // 新分支忽略 Id 字段：即使填了非法 Id 也不应阻止保存
        SetField(harness.Cut, "id", "not-a-guid");
        SetField(harness.Cut, "content", "branch content");
        ClickAction(harness.Cut, "save-advanced-branch");

        capturedBranch.Should().BeTrue();
        capturedDraft.Should().NotBeNull();
        capturedDraft!.Content.Should().Be("branch content");
        capturedDraft.Id.Should().Be(message.Id);
        harness.Cut.FindAll(".chat-msg-advanced-edit").Should().BeEmpty();
    }

    [Fact]
    public void AdvancedEditor_HostFailure_ShowsPopupAndKeepsEditorOpen()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((_, _, _) =>
            Task.FromResult(MessageEditResult.Fail(MessageEditErrorCodes.StorageFailure, "save failed")));

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        SetField(harness.Cut, "content", "new content");
        ClickAction(harness.Cut, "save-advanced");

        harness.Cut.Find(".chat-msg-advanced-edit").Should().NotBeNull();
        harness.Popup.Verify(
            p => p.ShowAsync("save failed", "chat.edit_failed_title", false), Times.Once);
    }

    [Fact]
    public void AdvancedEditor_HostThrows_ShowsGenericErrorAndKeepsEditorOpen()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((_, _, _) =>
            throw new InvalidOperationException("host contract violated"));

        var harness = RenderBubble(BuildContext(chat, saveAdvanced), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);
        ClickAction(harness.Cut, "save-advanced");

        harness.Cut.Find(".chat-msg-advanced-edit").Should().NotBeNull();
        harness.Popup.Verify(
            p => p.ShowAsync("chat.edit_failed_generic", "chat.edit_failed_title", false), Times.Once);
    }

    [Fact]
    public void AdvancedEditor_WhileGenerating_DisablesSaving()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var called = false;
        var saveAdvanced = new Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>((source, _, _) =>
        {
            called = true;
            return Task.FromResult(Ok(source));
        });

        var harness = RenderBubble(BuildContext(chat, saveAdvanced, isGenerating: true), message);
        using var _ = harness.Context;
        OpenAdvancedEditor(harness.Cut);

        harness.Cut.Find("[data-action='save-advanced']").HasAttribute("disabled").Should().BeTrue();
        harness.Cut.Find("[data-action='save-advanced-branch']").HasAttribute("disabled").Should().BeTrue();
        harness.Cut.Find(".chat-adv-generating").TextContent.Should().Contain("chatview.advanced.generating");
        called.Should().BeFalse();
    }

    [Fact]
    public void AdvancedEditButton_IsHiddenWhenHostDoesNotProvideCapability()
    {
        var message = UserMessage("original");
        var chat = BuildChat(message);
        var harness = RenderBubble(BuildContext(chat, saveAdvanced: null), message);
        using var _ = harness.Context;

        harness.Cut.FindAll("button").Should().NotContain(b => b.QuerySelector("i.bi-sliders") != null);
        harness.Cut.FindAll("button").Should().Contain(b => b.QuerySelector("i.bi-pencil") != null);
    }
}
