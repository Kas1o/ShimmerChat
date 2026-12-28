using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using ShimmerChat.Components.Pages;
using ShimmerChat.Singletons;
using ShimmerChatBuiltin.ChatView.Standard;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 对话界面配置页的渲染冒烟测试：默认配置文件必须能挂载，
/// 并以声明在标准界面上的编辑器渲染出工具调用显示方式与三个默认展开选项。
/// </summary>
public class ChatViewProfilesPageRenderTests
{
    private static readonly ChatViewInfo StandardView = new(
        "standard", "chatview.standard", "chatview.standard.desc", "💬", 0, true,
        typeof(StandardChatView), typeof(StandardChatViewConfig), typeof(StandardChatViewConfigEditor));

    [Fact]
    public async Task Page_RendersDefaultProfileAndStandardEditorOptions()
    {
        var kv = new MemoryKV();
        var registry = new StubRegistry(StandardView);
        var loc = new KeyLoc();
        var profiles = new ChatViewProfileService(
            kv, registry, loc, NullLogger<ChatViewProfileService>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IKVDataService>(kv);
        services.AddSingleton<IChatViewRegistry>(registry);
        services.AddSingleton<IChatViewProfileService>(profiles);
        services.AddSingleton<ILocService>(loc);
        services.AddSingleton(Mock.Of<IErrorBoundaryLogger>());
        services.AddSingleton(Mock.Of<IJSRuntime>());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ChatViewProfilesPage>(ParameterView.Empty);
            return output.ToHtmlString();
        });

        html.Should().Contain("chatview_profile.title");
        html.Should().Contain("chatview.profile.default_name");
        html.Should().Contain("chatview.standard.config.tool_display");
        html.Should().Contain("chatview-standard-expand-thinking");
        html.Should().Contain("chatview-standard-expand-toolcall");
        html.Should().Contain("chatview-standard-expand-toolresult");
        html.Should().Contain("chatview.standard.config.tool_display_normal");
        html.Should().Contain("chatview.standard.config.tool_display_aggregated");
        html.Should().Contain("chatview.standard.config.appearance");
        html.Should().Contain("chatview-standard-ai-bubble");
        html.Should().Contain("chatview-standard-show-username");
        html.Should().Contain("chatview-standard-show-agent-name");
        html.Should().Contain("chatview.standard.config.ai_bubble_hint");
        html.Should().Contain("chatview.standard.config.show_user_name_hint");
        html.Should().Contain("chatview.standard.config.show_agent_name_hint");
        html.Should().Contain("chatview.standard.config.width_hint");

        // 页面加载时默认配置文件已懒创建并带有标准界面的默认配置。
        var stored = profiles.GetAll().Single();
        stored.Id.Should().Be(ChatViewProfile.DefaultId);
        stored.BaseViewId.Should().Be("standard");
    }

    private sealed class KeyLoc : ILocService
    {
        public string CurrentCulture => "zh-CN";

        public IReadOnlyList<string> SupportedCultures => ["zh-CN", "en-US"];

        public string this[string key] => key;

        public string Format(string key, params object[] args) => $"{key}|{string.Join(",", args)}";

        public string Format(string key, params (string name, object value)[] args) => key;

        public void SetCulture(string culture) { }
    }

    private sealed class MemoryKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _store = new();

        public string? Read(string spaceId, string key)
            => _store.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _store[(spaceId, key)] = value;
    }

    private sealed class StubRegistry(params ChatViewInfo[] views) : IChatViewRegistry
    {
        public IReadOnlyList<ChatViewInfo> GetAll() => views;

        public ChatViewInfo? GetById(string? id)
            => string.IsNullOrWhiteSpace(id) ? null : views.FirstOrDefault(v => v.Id == id);

        public ChatViewInfo? GetDefault()
            => views.FirstOrDefault(v => v.IsDefault) ?? views.FirstOrDefault();
    }
}
