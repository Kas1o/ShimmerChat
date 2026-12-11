using ShimmerChatBuiltin.Mcp;

namespace ShimmerChatBuiltin.Tests.Mcp;

/// <summary>
/// Agent 级 MCP 加载清单：持久化语义、归一化与解析（含失败路径）。
/// 侧栏「只显示要求加载的端点」完全依赖这里的解析结果，因此成功与失败路径都要覆盖。
/// </summary>
public class McpAgentBindingTests
{
    private static readonly Guid AgentId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static McpEndpointConfig Endpoint(string key, string? name = null) => new()
    {
        Id = key,
        Key = key,
        Name = name ?? key,
        Command = "npx"
    };

    [Fact]
    public void Load_MissingKey_ReturnsEmptyBinding()
    {
        var kv = new InMemoryKvData();

        var binding = McpAgentBindingStore.Load(kv, AgentId);

        Assert.Empty(binding.Endpoints);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsKeysAndOrder()
    {
        var kv = new InMemoryKvData();
        var binding = new McpAgentBinding();
        binding.Add("zeta_1234");
        binding.Add("alpha_5678");

        McpAgentBindingStore.Save(kv, AgentId, binding);
        var loaded = McpAgentBindingStore.Load(kv, AgentId);

        Assert.Equal(["zeta_1234", "alpha_5678"], loaded.Endpoints);
    }

    [Fact]
    public void Load_CorruptJson_Throws()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpAgentBindingStore.SpaceId, McpAgentBindingStore.KeyFor(AgentId), "{ not json");

        Assert.Throws<McpConfigException>(() => McpAgentBindingStore.Load(kv, AgentId));
    }

    [Fact]
    public void Load_NullRoot_Throws()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpAgentBindingStore.SpaceId, McpAgentBindingStore.KeyFor(AgentId), "null");

        Assert.Throws<McpConfigException>(() => McpAgentBindingStore.Load(kv, AgentId));
    }

    [Fact]
    public void Load_TrimsAndDeduplicatesKeys()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpAgentBindingStore.SpaceId, McpAgentBindingStore.KeyFor(AgentId),
            """{"Endpoints":[" filesystem_a1b2 ", "", "FILESYSTEM_a1b2", "memory_c3d4"]}""");

        var loaded = McpAgentBindingStore.Load(kv, AgentId);

        Assert.Equal(["filesystem_a1b2", "memory_c3d4"], loaded.Endpoints);
    }

    [Fact]
    public void Load_NullEndpointCollection_NormalizesToEmpty()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpAgentBindingStore.SpaceId, McpAgentBindingStore.KeyFor(AgentId),
            """{"Endpoints":null}""");

        var loaded = McpAgentBindingStore.Load(kv, AgentId);

        Assert.Empty(loaded.Endpoints);
    }

    [Fact]
    public void Add_RejectsEmptyAndDuplicateKeys()
    {
        var binding = new McpAgentBinding();

        Assert.False(binding.Add(""));
        Assert.True(binding.Add("filesystem_a1b2"));
        Assert.False(binding.Add("FILESYSTEM_A1B2"));
        Assert.Single(binding.Endpoints);
    }

    [Fact]
    public void Remove_IsCaseInsensitiveAndReportsMisses()
    {
        var binding = new McpAgentBinding();
        binding.Add("filesystem_a1b2");

        Assert.True(binding.Remove("FILESYSTEM_A1B2"));
        Assert.Empty(binding.Endpoints);
        Assert.False(binding.Remove("filesystem_a1b2"));
    }

    [Fact]
    public void Save_EmptyAgentGuid_Throws()
    {
        var kv = new InMemoryKvData();

        Assert.Throws<ArgumentException>(() => McpAgentBindingStore.Save(kv, Guid.Empty, new McpAgentBinding()));
    }

    [Fact]
    public void KeyFor_IsFilesystemSafeAndStable()
    {
        var key = McpAgentBindingStore.KeyFor(AgentId);

        Assert.Equal("agent_11111111222233334444555555555555", key);
        Assert.DoesNotContain(':', key);
        Assert.DoesNotContain('/', key);
        Assert.DoesNotContain('\\', key);
    }

    [Fact]
    public void Resolve_KeepsBindingOrder_NotCatalogOrder()
    {
        var binding = new McpAgentBinding();
        binding.Add("second");
        binding.Add("first");

        var catalog = new List<McpEndpointConfig> { Endpoint("first"), Endpoint("second") };

        var resolution = McpAgentBindingStore.Resolve(binding, catalog);

        Assert.Equal(["second", "first"], resolution.Loadable.Select(e => e.Key));
        Assert.Empty(resolution.MissingKeys);
    }

    [Fact]
    public void Resolve_ReportsMissingKeys_InsteadOfSilentlyDropping()
    {
        var binding = new McpAgentBinding();
        binding.Add("gone_a1b2");
        binding.Add("present");

        var resolution = McpAgentBindingStore.Resolve(binding, [Endpoint("present")]);

        Assert.Equal(["present"], resolution.Loadable.Select(e => e.Key));
        Assert.Equal(["gone_a1b2"], resolution.MissingKeys);
    }

    [Fact]
    public void Resolve_DeduplicatesRepeatedKeys()
    {
        var binding = new McpAgentBinding();
        binding.Endpoints.Add("filesystem");
        binding.Endpoints.Add("FILESYSTEM");

        var resolution = McpAgentBindingStore.Resolve(binding, [Endpoint("filesystem")]);

        Assert.Single(resolution.Loadable);
    }

    [Fact]
    public void Resolve_EmptyBinding_ReturnsEmptyResult()
    {
        var resolution = McpAgentBindingStore.Resolve(new McpAgentBinding(), [Endpoint("filesystem")]);

        Assert.Empty(resolution.Loadable);
        Assert.Empty(resolution.MissingKeys);
    }
}
