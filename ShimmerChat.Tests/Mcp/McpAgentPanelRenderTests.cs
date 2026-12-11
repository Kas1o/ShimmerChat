using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShimmerChat.Singletons;
using ShimmerChatBuiltin.Mcp;
using ShimmerChatLib.Interface;
using ShimmerChatLib.Panel;

namespace ShimmerChat.Tests.Mcp;

/// <summary>
/// Agent 级 MCP 侧栏配置面板的渲染守卫：
/// 「只显示要求加载的配置」是产品承诺，必须在真实 Blazor 渲染下验证，
/// 而不是只测存储层解析。
/// </summary>
public sealed class McpAgentPanelRenderTests
{
    private readonly MemoryKV _kv = new();

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IKVDataService>(_kv);
        services.AddSingleton<ILocService>(new FakeLoc());
        services.AddSingleton<IPanelDraftStore>(new PanelDraftStore());
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private static async Task<string> RenderAsync<T>(IServiceProvider services, Dictionary<string, object?> parameters)
        where T : IComponent
    {
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters));
            return output.ToHtmlString();
        });
    }

    private static Dictionary<string, object?> AgentParameters(Guid agentGuid) => new()
    {
        ["AgentGuid"] = agentGuid,
        ["EventHandlerReg"] = (Action<IChatPanelEventHandler>)(_ => { }),
        ["PanelContext"] = null
    };

    private static McpEndpointConfig Endpoint(string key, string name) => new()
    {
        Id = key,
        Key = key,
        Name = name,
        Command = "npx"
    };

    [Fact]
    public async Task Panel_ShowsOnlyEndpointsOnTheLoadingList()
    {
        var agentGuid = Guid.NewGuid();
        var catalog = new List<McpEndpointConfig>
        {
            Endpoint("bound_a1b2", "Bound Server"),
            Endpoint("unbound_c3d4", "Unbound Server")
        };
        McpEndpointCatalog.Save(_kv, catalog);

        var binding = new McpAgentBinding();
        binding.Add("bound_a1b2");
        McpAgentBindingStore.Save(_kv, agentGuid, binding);

        await using var services = BuildServices();
        var html = await RenderAsync<McpAgentPanel>(services, AgentParameters(agentGuid));

        // 未加入清单的端点只允许出现在「添加」下拉里，不能作为清单行出现。
        html.Should().Contain("<strong>Bound Server</strong>");
        html.Should().NotContain("<strong>Unbound Server</strong>");
    }

    [Fact]
    public async Task Panel_WithoutBinding_ShowsEmptyState()
    {
        McpEndpointCatalog.Save(_kv, [Endpoint("filesystem_a1b2", "Filesystem Server")]);

        await using var services = BuildServices();
        var html = await RenderAsync<McpAgentPanel>(services, AgentParameters(Guid.NewGuid()));

        html.Should().Contain("panel_mcp_agent.empty");
        html.Should().NotContain("<strong>Filesystem Server</strong>");
    }

    [Fact]
    public async Task Panel_ReportsDanglingKeysInsteadOfHidingThem()
    {
        var agentGuid = Guid.NewGuid();
        McpEndpointCatalog.Save(_kv, []);

        var binding = new McpAgentBinding();
        binding.Add("deleted_a1b2");
        McpAgentBindingStore.Save(_kv, agentGuid, binding);

        await using var services = BuildServices();
        var html = await RenderAsync<McpAgentPanel>(services, AgentParameters(agentGuid));

        html.Should().Contain("deleted_a1b2");
        html.Should().Contain("panel_mcp_agent.missing");
        html.Should().Contain("panel_mcp_agent.missing_hint");
    }

    [Fact]
    public async Task Panel_CorruptBinding_ShowsExplicitErrorAndOnlyResetPath()
    {
        var agentGuid = Guid.NewGuid();
        McpEndpointCatalog.Save(_kv, [Endpoint("filesystem_a1b2", "Filesystem Server")]);
        _kv.Write(McpAgentBindingStore.SpaceId, McpAgentBindingStore.KeyFor(agentGuid), "{ broken");

        await using var services = BuildServices();
        var html = await RenderAsync<McpAgentPanel>(services, AgentParameters(agentGuid));

        // 损坏数据不能当成「没有要求加载」：必须报错，并只给清空重写这一条出口。
        html.Should().Contain("panel_mcp_agent.binding_failed");
        html.Should().Contain("panel_mcp_agent.reset_broken");
        html.Should().NotContain("Filesystem Server</strong>");
    }

    private sealed class MemoryKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _values = new();

        public string? Read(string spaceId, string key)
            => _values.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _values[(spaceId, key)] = value;
    }

    /// <summary>本地化桩：直接回显 Key，便于断言命中了哪个文案。</summary>
    private sealed class FakeLoc : ILocService
    {
        public string CurrentCulture => "zh-CN";

        public IReadOnlyList<string> SupportedCultures => ["zh-CN"];

        public string this[string key] => key;

        public string Format(string key, params object[] args) => key;

        public string Format(string key, params (string name, object value)[] args) => key;

        public void SetCulture(string culture)
        {
        }
    }
}
