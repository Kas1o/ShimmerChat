using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SharperLLM.Util;
using ShimmerChatBuiltin.SubAgent;
using ShimmerChatBuiltin.SubAgent.Sessions;
using ShimmerChatLib;
using ShimmerChatLib.Interface;
using ShimmerChatLib.Panel;

namespace ShimmerChat.Tests;

/// <summary>
/// SubAgent 会话面板（<see cref="ShimmerChatBuiltin.SubAgent.SubAgentSessionPanel"/>）的渲染守卫：
/// 面板必须能在空索引、已有会话与坏索引三种状态下挂载，并渲染出筛选 / 自动刷新入口，
/// 坏索引不得静默显示成「暂无会话」。
/// <para>
/// 另一条同样重要的契约：索引里写着 Running、但进程内没有对应运行记录的会话，
/// 必须显式显示为「无活动」，不能算作进行中。
/// </para>
/// </summary>
public sealed class SubAgentSessionPanelRenderTests
{
    private sealed class FakeLoc : ILocService
    {
        public string CurrentCulture => "zh-CN";

        public IReadOnlyList<string> SupportedCultures => ["zh-CN"];

        public string this[string key] => key;

        public string Format(string key, params object[] args)
            => args.Length == 0 ? key : $"{key}:{string.Join(",", args.Select(a => a?.ToString() ?? string.Empty))}";

        public string Format(string key, params (string name, object value)[] args)
            => args.Length == 0 ? key : $"{key}:{string.Join(",", args.Select(a => a.value?.ToString() ?? string.Empty))}";

        public void SetCulture(string culture)
        {
        }
    }

    private sealed class FakeDisplay : IMessageDisplayService
    {
        public bool DebugModeEnabled { get; set; }

        public MarkupString Render(string markdownText, Chat? chat = null, Agent? agent = null)
            => new(markdownText);

        public void SaveDebugModeSetting()
        {
        }
    }

    private sealed class FakeDebugOutput : IDebugOutputService
    {
        public List<string> Writes { get; } = [];

        public void Write(string source, string category, string content) => Writes.Add($"{source}/{category}: {content}");

        public List<ShimmerChatLib.Models.DebugOutputEntry> GetEntries(int skip, int take, string? sourceFilter = null, string? categoryFilter = null, string? keyword = null, DateTime? from = null, DateTime? to = null)
            => [];

        public int GetCount(string? sourceFilter = null, string? categoryFilter = null, string? keyword = null, DateTime? from = null, DateTime? to = null)
            => 0;

        public List<string> GetSources() => [];

        public List<string> GetCategories() => [];

        public bool DeleteEntry(Guid id) => false;

        public int TrimToRecent(int keep) => 0;

        public int DeleteOlderThan(DateTime cutoffUtc) => 0;

        public void ClearAll()
        {
        }
    }

    private sealed class FakeKVData : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _data = new();

        public string? Read(string spaceId, string key)
            => _data.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value) => _data[(spaceId, key)] = value;
    }

    private sealed class FakeJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw new NotSupportedException($"静态渲染不应调用 JS interop：{identifier}");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw new NotSupportedException($"静态渲染不应调用 JS interop：{identifier}");
    }

    private static ServiceProvider BuildServices(FakeKVData kv, FakeDebugOutput debug)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IKVDataService>(kv);
        services.AddSingleton<ILocService>(new FakeLoc());
        services.AddSingleton<IMessageDisplayService>(new FakeDisplay());
        services.AddSingleton<IDebugOutputService>(debug);
        services.AddSingleton<IJSRuntime>(new FakeJsRuntime());
        return services.BuildServiceProvider();
    }

    private static async Task<string> RenderAsync(IServiceProvider services)
    {
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ShimmerChatBuiltin.SubAgent.SubAgentSessionPanel>(
                ParameterView.Empty);
            return output.ToHtmlString();
        });
    }

    private static void SeedSession(
        FakeKVData kv, FakeDebugOutput debug, SubAgentConfig config, string title, string task)
    {
        using var scope = SubAgentSessionStore.StartNew(
            kv, debug, config, title, UserMessage(task), Guid.NewGuid(), Guid.NewGuid()).Scope!;
        scope.Complete($"output for {title}");
    }

    /// <summary>造一条「索引里还在 Running、但没有任何活动记录」的会话（进程退出后的现场）。</summary>
    private static Guid SeedStaleRunningSession(
        FakeKVData kv, FakeDebugOutput debug, SubAgentConfig config, string title, string task)
    {
        var started = SubAgentSessionStore.StartNew(
            kv, debug, config, title, UserMessage(task), Guid.NewGuid(), Guid.NewGuid());
        var id = started.Scope!.Session.Id;
        started.Scope!.Dispose();
        return id;
    }

    private static Message UserMessage(string text)
        => SubAgentSessionMessages.FromPrompt(new ChatMessage { Content = text }, PromptBuilder.From.user);

    /// <summary>
    /// 清掉上一个测试留下的已结束运行：登记表是进程级内存状态，终态会保留一小段时间，
    /// 不清掉会让「空索引应当显示空闲行」之类的断言受测试顺序影响。
    /// </summary>
    private static void EvictFinishedRuns()
        => SubAgentActivityRegistry.Snapshot(
            DateTime.Now + SubAgentActivityRegistry.TerminalRetention + TimeSpan.FromSeconds(1));

    [Fact]
    public void Panel_IsFlushSettingsPanel_SoTheHostSkipsTheOuterTitleAndCard()
    {
        // 全幅监视页：宿主不能再套标题与卡片，否则又会挤掉一屏的空间。
        var attribute = typeof(SubAgentSessionPanel).GetCustomAttribute<PluginPanelAttribute>();
        attribute.Should().NotBeNull();
        attribute!.PanelDisplayPlace.Should().Be(ShimmerChatLib.Panel.PanelDisplayPlace.Settings);
        attribute.Flush.Should().BeTrue();
    }

    [Fact]
    public async Task EmptyIndex_RendersEmptyStateLiveIdleLineAndToolbar()
    {
        EvictFinishedRuns();
        var kv = new FakeKVData();
        using var services = BuildServices(kv, new FakeDebugOutput());

        var html = await RenderAsync(services);

        html.Should().Contain("panel_sub_agent_sessions.empty");
        html.Should().Contain("panel_sub_agent_sessions.live_none");
        html.Should().Contain("panel_sub_agent_sessions.refresh");
        html.Should().Contain("panel_sub_agent_sessions.auto_refresh");
        html.Should().Contain("panel_sub_agent_sessions.search_placeholder");
        // 没有会话时仍然渲染状态筛选（计数为 0），只是列表区显示空状态
        html.Should().Contain("panel_sub_agent_sessions.filter_all");
        html.Should().Contain("sx-live");
        // 页面不再有标题：标题由侧栏选中项表达，顶部只留操作行
        html.Should().NotContain("<h1");
        html.Should().NotContain("<h2");
    }

    [Fact]
    public async Task Sessions_RenderGroupedListWithStatusChipsAndFilterUi()
    {
        EvictFinishedRuns();
        var kv = new FakeKVData();
        var debug = new FakeDebugOutput();

        SeedSession(kv, debug, new SubAgentConfig { Name = "researcher" }, "课题调研", "整理资料");
        SeedSession(kv, debug, new SubAgentConfig { Name = "writer" }, "写成稿", "写一份总结");

        using var services = BuildServices(kv, debug);
        var html = System.Net.WebUtility.HtmlDecode(await RenderAsync(services));

        html.Should().Contain("researcher");
        html.Should().Contain("writer");
        html.Should().Contain("课题调研");
        html.Should().Contain("panel_sub_agent_sessions.filter_all");
        html.Should().Contain("panel_sub_agent_sessions.sort_label");
        html.Should().Contain("panel_sub_agent_sessions.status_completed");
        // 列表行：一屏内的紧凑行结构
        html.Should().Contain("sx-row");
        debug.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task CorruptedIndex_ShowsExplicitErrorInsteadOfEmptyState()
    {
        var kv = new FakeKVData();
        kv.Write(SubAgentSessionStore.SpaceId, SubAgentSessionStore.IndexKey, "{ broken");
        var debug = new FakeDebugOutput();

        using var services = BuildServices(kv, debug);
        var html = await RenderAsync(services);

        html.Should().Contain("panel_sub_agent_sessions.index_error");
        html.Should().Contain("corrupted");
        // 坏索引必须留下排障痕迹，不能只靠界面提示
        debug.Writes.Should().Contain(w => w.Contains("Session index unavailable"));
    }

    [Fact]
    public async Task LiveRegistry_RendersRunningRowAndMarksIndexOnlyRunningAsNoActivity()
    {
        EvictFinishedRuns();
        var kv = new FakeKVData();
        var debug = new FakeDebugOutput();
        var config = new SubAgentConfig { Name = "researcher" };
        var summary = SubAgentSessionStore.StartNew(
            kv, debug, config, "正在跑的任务", UserMessage("整理资料"), Guid.NewGuid(), Guid.NewGuid());
        var liveSessionId = summary.Scope!.Session.Id;

        // 另造一条只剩索引状态 Running 的会话：没有活动记录 ⇒ 必须显示为「无活动」
        SeedStaleRunningSession(kv, debug, new SubAgentConfig { Name = "writer" }, "中断的任务", "写一份总结");

        using var activity = SubAgentActivityRegistry.Begin(
            config.Guid, config.Name, "正在跑的任务", liveSessionId, messageCount: 1, debug);
        activity.BeginRound();
        activity.BeginToolCalls(["web_search"]);

        using (var services = BuildServices(kv, debug))
        {
            var html = await RenderAsync(services);

            // 实时监视：一行运行记录，含阶段与工具
            html.Should().Contain("sx-run");
            html.Should().Contain("panel_sub_agent_sessions.live_title");
            html.Should().Contain("panel_sub_agent_sessions.phase_tools");
            html.Should().Contain("web_search");

            // 索引里 Running 但没有运行记录的会话显式降级
            html.Should().Contain("panel_sub_agent_sessions.status_interrupted");
            html.Should().Contain("panel_sub_agent_sessions.status_interrupted_hint");
        }

        summary.Scope.Dispose();
        activity.Dispose();
        EvictFinishedRuns();
    }
}
