using System.Net;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ShimmerChatBuiltin.ChatView.Standard;
using ShimmerChatLib;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Components;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 中央内容区宽度的交互与持久化：键盘微调、双击复位与 JS 拖拽落点都回到同一个
/// KV 偏好；越界回调必须被显式拒绝并记录告警。
/// </summary>
public class ChatContentWidthInteractionTests
{
    private sealed class MemoryKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _store = new();

        public string? Read(string spaceId, string key)
            => _store.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _store[(spaceId, key)] = value;
    }

    private sealed record Harness(
        BunitContext Context,
        IRenderedComponent<StandardChatView> Cut,
        MemoryKV Kv,
        Mock<ILogger<ChatViewShell>> Logger);

    private static ChatViewContext BuildContext(StandardChatViewConfig config)
    {
        var chat = new Chat { Name = "Width Test" };
        chat.AddMessage(new Message
        {
            sender = Sender.User,
            timestamp = DateTime.Now,
            Content = "hello"
        });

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
            IsGenerating = () => false,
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

    private static Harness Render(StandardChatViewConfig? config = null, string? storedWidth = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;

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

        var kv = new MemoryKV();
        if (storedWidth != null)
            kv.Write(ChatContentWidth.SpaceId, ChatContentWidth.Key, storedWidth);

        var images = new Mock<IImageAttachmentService>();
        images.Setup(i => i.GetDisplayUrl(It.IsAny<MessageImage>())).Returns("/userimages/rendered.png");

        var interactions = new Mock<IToolInteractionService>();
        interactions.Setup(i => i.GetPending(It.IsAny<Guid>())).Returns(Array.Empty<ToolInteractionPending>());

        var kbLogger = new Mock<ILogger<ChatViewShell>>();
        kbLogger.Setup(l => l.Log(
            It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()));

        ctx.Services.AddLogging();
        ctx.Services.AddSingleton(display.Object);
        ctx.Services.AddSingleton(loc.Object);
        ctx.Services.AddSingleton<IKVDataService>(kv);
        ctx.Services.AddSingleton(images.Object);
        ctx.Services.AddSingleton(interactions.Object);
        ctx.Services.AddSingleton(Mock.Of<IMessageStoreService>());
        ctx.Services.AddSingleton(Mock.Of<IPopupService>());
        ctx.Services.AddSingleton(kbLogger.Object);

        var configValue = config ?? new StandardChatViewConfig();
        var cut = ctx.Render<StandardChatView>(
            ps => ps.Add(p => p.Context, BuildContext(configValue)));

        return new Harness(ctx, cut, kv, kbLogger);
    }

    [Fact]
    public async Task KeyboardArrow_AdjustsAndPersistsContentWidth()
    {
        var harness = Render(storedWidth: "1000");
        using var _ = harness.Context;

        var right = harness.Cut.Find("[data-chat-resize='right']");
        await right.TriggerEventAsync("onkeydown", new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs
        {
            Key = "ArrowRight"
        });

        await harness.Cut.WaitForAssertionAsync(() =>
        {
            harness.Kv.Read(ChatContentWidth.SpaceId, ChatContentWidth.Key).Should().Be("1032");
            harness.Cut.Find(".chat-page").GetAttribute("style").Should().Contain("--chat-content-width: 1032px");
            harness.Cut.FindAll("[role='separator']")[0].GetAttribute("aria-valuenow").Should().Be("1032");
        });
    }

    [Fact]
    public async Task JsDragCommit_PersistsWidthAndDoubleClickRestoresDefault()
    {
        var harness = Render();
        using var _ = harness.Context;

        await harness.Cut.FindComponent<ShimmerChatLib.Components.ChatViewShell>()
            .Instance.OnContentResizeCommitted(1180);

        await harness.Cut.WaitForAssertionAsync(() =>
        {
            harness.Kv.Read(ChatContentWidth.SpaceId, ChatContentWidth.Key).Should().Be("1180");
            harness.Cut.Find(".chat-page").GetAttribute("style").Should().Contain("--chat-content-width: 1180px");
        });

        await harness.Cut.Find("[data-chat-resize='left']")
            .TriggerEventAsync("ondblclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        await harness.Cut.WaitForAssertionAsync(() =>
        {
            harness.Kv.Read(ChatContentWidth.SpaceId, ChatContentWidth.Key)
                .Should().Be(ChatContentWidth.Format(ChatContentWidth.Default));
            harness.Cut.Find(".chat-page").GetAttribute("style")
                .Should().Contain($"--chat-content-width: {ChatContentWidth.Default}px");
        });
    }

    [Fact]
    public async Task JsCommit_OutOfRange_IsRejectedAndLogged()
    {
        var harness = Render(storedWidth: "1100");
        using var _ = harness.Context;

        await harness.Cut.FindComponent<ShimmerChatLib.Components.ChatViewShell>()
            .Instance.OnContentResizeCommitted(2000);

        harness.Kv.Read(ChatContentWidth.SpaceId, ChatContentWidth.Key).Should().Be("1100");
        harness.Cut.Find(".chat-page").GetAttribute("style").Should().Contain("--chat-content-width: 1100px");
        harness.Logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("Ignored invalid content width")),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task DisposingInteractiveShell_DetachesRegisteredJsListenersOnce()
    {
        var harness = Render();
        using var _ = harness.Context;

        var invocations = harness.Context.JSInterop.Invocations;
        invocations.Identifiers.Should().Contain(
            ["chatImageDrop.attach", "chatScroll.subscribe", "chatContentResize.attach"]);

        var shell = harness.Cut.FindComponent<ShimmerChatLib.Components.ChatViewShell>().Instance;
        await harness.Cut.InvokeAsync(() => shell.DisposeAsync().AsTask());

        invocations["chatImageDrop.detach"].Should().ContainSingle();
        invocations["chatScroll.unsubscribe"].Should().ContainSingle();
        invocations["chatContentResize.detach"].Should().ContainSingle();

        // bUnit 释放根组件时会再次调用 DisposeAsync；已注销的监听不得重复注销。
        await harness.Cut.InvokeAsync(() => shell.DisposeAsync().AsTask());
        invocations["chatImageDrop.detach"].Should().ContainSingle();
        invocations["chatScroll.unsubscribe"].Should().ContainSingle();
        invocations["chatContentResize.detach"].Should().ContainSingle();
    }
}
