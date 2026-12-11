using ShimmerChatBuiltin.Mcp;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Mcp;

/// <summary>内存版 KVData，用于目录读写测试。</summary>
internal sealed class InMemoryKvData : IKVDataService
{
    private readonly Dictionary<(string Space, string Key), string> _values = new();

    public string? Read(string spaceId, string key) =>
        _values.TryGetValue((spaceId, key), out var value) ? value : null;

    public void Write(string spaceId, string key, string value) => _values[(spaceId, key)] = value;
}

/// <summary>
/// 本地化桩。两个重载都实现（接口要求），但各返回可区分的标记，
/// 以便确认被测代码实际命中的是位置插值还是命名插值。
/// </summary>
internal sealed class PassthroughLoc : ILocService
{
    public string CurrentCulture => "en-US";
    public IReadOnlyList<string> SupportedCultures => ["en-US"];

    public string this[string key] => key;

    public string Format(string key, params object[] args) =>
        "POSITIONAL(" + key + ":" + string.Join(",", args.Select(a => a?.ToString() ?? "null")) + ")";

    public string Format(string key, params (string name, object value)[] args) =>
        "NAMED(" + key + ":" + string.Join(",", args.Select(a => a.name + "=" + (a.value?.ToString() ?? "null"))) + ")";

    public void SetCulture(string culture) { }
}

public class McpEndpointCatalogTests
{
    [Fact]
    public void Load_ReturnsEmpty_WhenKeyMissing()
    {
        var kv = new InMemoryKvData();
        Assert.Empty(McpEndpointCatalog.Load(kv));
    }

    [Fact]
    public void SaveThenLoad_RoundTripsAllFields()
    {
        var kv = new InMemoryKvData();
        var original = new McpEndpointConfig
        {
            Id = "filesystem",
            Name = "Filesystem",
            Transport = McpTransportType.Stdio,
            Command = "npx",
            Arguments = ["-y", "@modelcontextprotocol/server-filesystem", "D:\\data"],
            Environment = ["API_KEY=secret"],
            InheritEnvironment = false,
            WorkingDirectory = "D:\\work",
            InitializationTimeoutSeconds = 45,
            ExposeTools = true,
            ToolsEnabledByDefault = false,
            Tools = [new McpNamedToggle { Name = "read_file", Enabled = true }],
            ResourceInjection = McpResourceInjection.Selected,
            Resources = [new McpNamedToggle { Name = "file:///a.md", Enabled = true }],
            ExposeResourceReadTool = true,
            ResourceCharBudget = 12345,
            LogLevel = McpLogLevel.Debug
        };

        McpEndpointCatalog.Save(kv, [original]);
        var loaded = McpEndpointCatalog.Load(kv);

        var actual = Assert.Single(loaded);
        Assert.Equal("filesystem", actual.Id);
        Assert.Equal("filesystem", actual.Key); // 旧数据没有 Key 时由 Id 懒迁移
        Assert.Equal("npx", actual.Command);
        Assert.Equal(3, actual.Arguments.Count);
        Assert.False(actual.InheritEnvironment);
        Assert.Equal(45, actual.InitializationTimeoutSeconds);
        Assert.False(actual.ToolsEnabledByDefault);
        Assert.True(actual.ExposeResourceReadTool);
        Assert.Equal(12345, actual.ResourceCharBudget);
        Assert.Equal(McpResourceInjection.Selected, actual.ResourceInjection);
        Assert.Equal(McpLogLevel.Debug, actual.LogLevel);
        Assert.Single(actual.Tools);
        Assert.Single(actual.Resources);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsHttpFields()
    {
        var kv = new InMemoryKvData();
        var config = new McpEndpointConfig
        {
            Id = "remote",
            Name = "Remote",
            Transport = McpTransportType.Http,
            Url = "https://example.com/mcp",
            HttpMode = McpHttpMode.StreamableHttp,
            Headers = ["Authorization: Bearer token"],
            InitializationTimeoutSeconds = 12
        };

        McpEndpointCatalog.Save(kv, [config]);
        var actual = Assert.Single(McpEndpointCatalog.Load(kv));

        Assert.Equal(McpTransportType.Http, actual.Transport);
        Assert.Equal("https://example.com/mcp", actual.Url);
        Assert.Equal(McpHttpMode.StreamableHttp, actual.HttpMode);
        Assert.Single(actual.Headers);
    }

    [Theory]
    [InlineData(McpLogLevel.Off, McpLogLevel.Off, true)]
    [InlineData(McpLogLevel.Off, McpLogLevel.Error, false)]
    [InlineData(McpLogLevel.Off, McpLogLevel.Debug, false)]
    [InlineData(McpLogLevel.Error, McpLogLevel.Error, true)]
    [InlineData(McpLogLevel.Error, McpLogLevel.Info, false)]
    [InlineData(McpLogLevel.Info, McpLogLevel.Info, true)]
    [InlineData(McpLogLevel.Info, McpLogLevel.Error, true)]
    [InlineData(McpLogLevel.Debug, McpLogLevel.Info, true)]
    public void LogsAt_RespectsThreshold(McpLogLevel configured, McpLogLevel requested, bool expected)
    {
        var config = new McpEndpointConfig { LogLevel = configured };

        Assert.Equal(expected, config.LogsAt(requested));
    }

    [Fact]
    public void Load_IgnoresLegacyEnabledField()
    {
        // 「启用」功能已移除：旧数据里的 Enabled 字段必须仍可读取（忽略即可），
        // 且类型上不再存在该属性，避免出现第二套「是否加载」的判断。
        Assert.Null(typeof(McpEndpointConfig).GetProperty("Enabled"));

        var kv = new InMemoryKvData();
        kv.Write(McpEndpointCatalog.SpaceId, McpEndpointCatalog.Key,
            """[{"Id":"legacy","Name":"Legacy","Enabled":false,"Command":"npx"}]""");

        var actual = Assert.Single(McpEndpointCatalog.Load(kv));

        Assert.Equal("legacy", actual.Id);
        Assert.Equal("Legacy", actual.Name);
    }

    [Fact]
    public void Load_ThrowsReportableError_WhenJsonBroken()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpEndpointCatalog.SpaceId, McpEndpointCatalog.Key, "{ not json");

        var ex = Assert.Throws<McpConfigException>(() => McpEndpointCatalog.Load(kv));
        Assert.Contains("not valid JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_ThrowsReportableError_WhenJsonIsNullLiteral()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpEndpointCatalog.SpaceId, McpEndpointCatalog.Key, "null");

        Assert.Throws<McpConfigException>(() => McpEndpointCatalog.Load(kv));
    }

    [Fact]
    public void Load_NormalizesExplicitNullCollections()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpEndpointCatalog.SpaceId, McpEndpointCatalog.Key,
            """[{"Id":"a","Name":"A","Command":"npx","Arguments":null,"Environment":null,"Headers":null,"Tools":null,"Resources":null}]""");

        var actual = Assert.Single(McpEndpointCatalog.Load(kv));

        Assert.NotNull(actual.Arguments);
        Assert.NotNull(actual.Environment);
        Assert.NotNull(actual.Headers);
        Assert.NotNull(actual.Tools);
        Assert.NotNull(actual.Resources);
    }

    [Fact]
    public void Load_ThrowsReportableError_WhenCatalogContainsNullEntry()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpEndpointCatalog.SpaceId, McpEndpointCatalog.Key, "[null]");

        var ex = Assert.Throws<McpConfigException>(() => McpEndpointCatalog.Load(kv));
        Assert.Contains("null entry", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Filesystem Server", "filesystem_server")]
    [InlineData("my-mcp/tools", "my_mcp_tools")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("***", "server")]
    [InlineData("2024 tools", "s_2024_tools")]
    [InlineData("a  b", "a_b")]
    public void NormalizeId_ProducesIdentifierSafeIds(string input, string expected)
    {
        Assert.Equal(expected, McpEndpointCatalog.NormalizeId(input));
    }

    [Fact]
    public void CreateUniqueId_SuffixesOnCollision()
    {
        var existing = new List<McpEndpointConfig> { new() { Id = "filesystem" } };

        var id = McpEndpointCatalog.CreateUniqueId("filesystem", existing);

        Assert.Equal("filesystem_2", id);
    }

    [Fact]
    public void CreateUniqueId_FallsBackToBase_WhenFree()
    {
        var id = McpEndpointCatalog.CreateUniqueId("Filesystem", []);
        Assert.Equal("filesystem", id);
    }

    [Fact]
    public void Find_IsCaseInsensitive()
    {
        var endpoints = new List<McpEndpointConfig> { new() { Id = "Filesystem" } };
        Assert.NotNull(McpEndpointCatalog.Find(endpoints, "filesystem"));
        Assert.Null(McpEndpointCatalog.Find(endpoints, "other"));
    }

    [Fact]
    public void Find_ResolvesStableKey_AfterIdRename()
    {
        var endpoint = new McpEndpointConfig { Id = "filesystem", Key = "filesystem_1a2b3c4d" };

        endpoint.Id = "fs-renamed"; // 模拟用户修改 Id

        var endpoints = new List<McpEndpointConfig> { endpoint };
        Assert.Same(endpoint, McpEndpointCatalog.Find(endpoints, "filesystem_1a2b3c4d"));
        Assert.Null(McpEndpointCatalog.Find(endpoints, "fs-renamed")); // Id 不再作为引用键
        Assert.Null(McpEndpointCatalog.Find(endpoints, "filesystem")); // 旧 Id 已释放
    }

    [Fact]
    public void Load_PreservesStableKey_WhenIdDiffers()
    {
        var kv = new InMemoryKvData();
        kv.Write(McpEndpointCatalog.SpaceId, McpEndpointCatalog.Key,
            """[{"Id":"renamed","Key":"original_1a2b3c4d","Name":"A","Command":"npx"}]""");

        var actual = Assert.Single(McpEndpointCatalog.Load(kv));

        Assert.Equal("renamed", actual.Id);
        Assert.Equal("original_1a2b3c4d", actual.Key);
    }

    [Fact]
    public void CreateNew_AllocatesDistinctIdAndStableKey()
    {
        var endpoint = McpEndpointCatalog.CreateNew("My Server", []);

        Assert.Equal("my_server", endpoint.Id);
        Assert.StartsWith("my_server_", endpoint.Key, StringComparison.Ordinal);
        Assert.NotEqual(endpoint.Id, endpoint.Key);
    }

    [Fact]
    public void CreateUniqueId_AvoidsExistingReferenceKeys()
    {
        var existing = new List<McpEndpointConfig>
        {
            new() { Id = "renamed", Key = "filesystem_1a2b3c4d" }
        };

        var id = McpEndpointCatalog.CreateUniqueId("filesystem", existing);

        Assert.Equal("filesystem", id); // Key 带后缀，不占用裸名称
        Assert.NotEqual("filesystem_1a2b3c4d", id);
    }

    [Fact]
    public void CreateReferenceKey_AvoidsExistingTokens()
    {
        var existing = new List<McpEndpointConfig> { new() { Id = "filesystem", Key = "filesystem_1a2b3c4d" } };

        var key = McpEndpointCatalog.CreateReferenceKey("filesystem", existing);

        Assert.StartsWith("filesystem_", key, StringComparison.Ordinal);
        Assert.NotEqual("filesystem_1a2b3c4d", key);
    }

    [Fact]
    public void FindReferenceCollisions_ReportsIdsAndKeysSharedAcrossEndpoints()
    {
        var endpoints = new List<McpEndpointConfig>
        {
            new() { Id = "a", Key = "a" },
            new() { Id = "b", Key = "a" },      // 与上一个端点的 Key 冲突
            new() { Id = "c", Key = "c" },
            new() { Id = "c", Key = "c_2" }     // Id 冲突
        };

        var collisions = McpEndpointCatalog.FindReferenceCollisions(endpoints);

        Assert.Contains("a", collisions);
        Assert.Contains("c", collisions);
        Assert.DoesNotContain("b", collisions);
    }

    [Fact]
    public void FindReferenceCollisions_AllowsSameIdAndKeyOnOneEndpoint()
    {
        var endpoints = new List<McpEndpointConfig> { new() { Id = "a", Key = "a" } };

        Assert.Empty(McpEndpointCatalog.FindReferenceCollisions(endpoints));
    }

    [Fact]
    public void ParseEnvironment_SplitsOnFirstEquals()
    {
        var parsed = McpEndpointCatalog.ParseEnvironment(["A=1", "B=x=y", "broken", "=2", ""]);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("1", parsed["A"]);
        Assert.Equal("x=y", parsed["B"]);
    }

    [Fact]
    public void ParseHeaders_TrimsNameAndValue()
    {
        var parsed = McpEndpointCatalog.ParseHeaders([" Authorization :  Bearer t ", "broken"]);

        var only = Assert.Single(parsed);
        Assert.Equal("Bearer t", only.Value);
    }

    [Fact]
    public void Clone_IsDeepCopy()
    {
        var source = new McpEndpointConfig
        {
            Id = "a",
            Name = "A",
            Arguments = ["one"],
            Tools = [new McpNamedToggle { Name = "t", Enabled = true }]
        };

        var clone = McpEndpointCatalog.Clone(source);
        clone.Arguments.Add("two");
        clone.Tools[0].Enabled = false;

        Assert.Single(source.Arguments);
        Assert.True(source.Tools[0].Enabled);
    }
}

public class McpEndpointValidationTests
{
    private readonly PassthroughLoc _loc = new();

    [Fact]
    public void Validate_RequiresName()
    {
        var config = new McpEndpointConfig { Id = "a", Command = "npx" };
        var errors = McpEndpointCatalog.Validate(config, _loc);
        Assert.Contains("mcp_err.name_required", errors);
    }

    [Fact]
    public void Validate_RejectsIdWithIllegalCharacters()
    {
        var config = new McpEndpointConfig { Id = "bad-id", Name = "x", Command = "npx" };
        var errors = McpEndpointCatalog.Validate(config, _loc);
        Assert.Contains("mcp_err.id_charset", errors);
    }

    [Fact]
    public void Validate_Stdio_RequiresCommandAndPositiveTimeout()
    {
        var config = new McpEndpointConfig
        {
            Id = "a",
            Name = "A",
            Transport = McpTransportType.Stdio,
            InitializationTimeoutSeconds = 0
        };

        var errors = McpEndpointCatalog.Validate(config, _loc);

        Assert.Contains("mcp_err.command_required", errors);
        Assert.Contains("mcp_err.timeout_positive", errors);
    }

    [Fact]
    public void Validate_Stdio_ReportsMalformedEnvironment()
    {
        var config = new McpEndpointConfig
        {
            Id = "a",
            Name = "A",
            Command = "npx",
            Environment = ["GOOD=1", "BAD"]
        };

        var errors = McpEndpointCatalog.Validate(config, _loc);

        var message = Assert.Single(errors);
        // 确认命中位置插值重载，并且出错的原始行被原样带出（生产实现为 string.Format）。
        Assert.StartsWith("POSITIONAL(mcp_err.env_format:", message, StringComparison.Ordinal);
        Assert.Contains("BAD", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://example.com")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    public void Validate_Http_RejectsNonAbsoluteHttpUrls(string url)
    {
        var config = new McpEndpointConfig
        {
            Id = "a",
            Name = "A",
            Transport = McpTransportType.Http,
            Url = url
        };

        var errors = McpEndpointCatalog.Validate(config, _loc);

        Assert.Contains(errors, e => e.Contains("mcp_err.url", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_Http_AcceptsHttpsUrl()
    {
        var config = new McpEndpointConfig
        {
            Id = "a",
            Name = "A",
            Transport = McpTransportType.Http,
            Url = "https://example.com/mcp"
        };

        Assert.Empty(McpEndpointCatalog.Validate(config, _loc));
    }

    [Fact]
    public void Validate_ReportsNegativeBudget()
    {
        var config = new McpEndpointConfig
        {
            Id = "a",
            Name = "A",
            Command = "npx",
            ResourceCharBudget = -1
        };

        Assert.Contains("mcp_err.budget_negative", McpEndpointCatalog.Validate(config, _loc));
    }
}

public class McpToolToggleTests
{
    private static readonly string[] Available = ["read", "write", "list"];

    [Fact]
    public void ToolsEnabledByDefault_ExposesAllUnknownTools()
    {
        var config = new McpEndpointConfig { ToolsEnabledByDefault = true };

        Assert.Equal(Available, config.ResolveEnabledTools(Available));
    }

    [Fact]
    public void ToolsEnabledByDefault_RespectsExplicitDisable()
    {
        var config = new McpEndpointConfig { ToolsEnabledByDefault = true };
        config.SetToolEnabled("write", false);

        Assert.Equal(["read", "list"], config.ResolveEnabledTools(Available));
    }

    [Fact]
    public void ToolsDisabledByDefault_OnlyExposesExplicitlyEnabled()
    {
        var config = new McpEndpointConfig { ToolsEnabledByDefault = false };
        config.SetToolEnabled("list", true);

        Assert.Equal(["list"], config.ResolveEnabledTools(Available));
    }

    [Fact]
    public void IsToolEnabled_FallsBackToDefaultForUnknownTool()
    {
        var config = new McpEndpointConfig { ToolsEnabledByDefault = false };
        Assert.False(config.IsToolEnabled("never-seen"));
    }

    [Fact]
    public void ResourceInjectionOff_ExposesNothing()
    {
        var config = new McpEndpointConfig { ResourceInjection = McpResourceInjection.Off };
        config.SetResourceEnabled("file:///a", true);

        Assert.Equal(["file:///a"], config.ResolveEnabledResources(["file:///a", "file:///b"]));
    }

    [Fact]
    public void ResourceInjectionSelected_OnlyExposesChecked()
    {
        var config = new McpEndpointConfig { ResourceInjection = McpResourceInjection.Selected };
        config.SetResourceEnabled("file:///b", true);

        Assert.Equal(["file:///b"], config.ResolveEnabledResources(["file:///a", "file:///b"]));
    }

    [Fact]
    public void ResourceInjectionAll_ExposesEverythingExceptExplicitOff()
    {
        var config = new McpEndpointConfig { ResourceInjection = McpResourceInjection.All };
        config.SetResourceEnabled("file:///a", false);

        Assert.Equal(["file:///b"], config.ResolveEnabledResources(["file:///a", "file:///b"]));
    }

    [Fact]
    public void SetToggle_DoesNotDuplicateEntries()
    {
        var config = new McpEndpointConfig();
        config.SetToolEnabled("read", true);
        config.SetToolEnabled("read", false);

        var toggle = Assert.Single(config.Tools);
        Assert.False(toggle.Enabled);
    }
}
