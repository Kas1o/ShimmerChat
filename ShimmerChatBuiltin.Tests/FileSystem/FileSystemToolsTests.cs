using ShimmerChatBuiltin.Tests.Generation.Nodes;
using ShimmerChatBuiltin.Tests.SubAgent;

namespace ShimmerChatBuiltin.Tests.FileSystem;

/// <summary>
/// 文件系统工具（read / write / edit / browse）迁移到 IToolV3 后的契约：
/// 结构化失败码、异步 IO 的取消响应、以及不静默修正参数。
/// </summary>
public class FileSystemToolsTests : NodeTestBase, IDisposable
{
    private readonly FakeKVDataService _kv = new();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "shimmer-fs-tool-" + Guid.NewGuid().ToString("N"));

    public FileSystemToolsTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    private string PathOf(string name) => Path.Combine(_directory, name);

    /// <summary>Create 是静态接口方法，只能通过具体类型的静态成员调用；这里显式分派。</summary>
    private FileSystemReadToolV2 ReadTool() => (FileSystemReadToolV2)FileSystemReadToolV2.Create(Env());
    private FileSystemWriteToolV2 WriteTool() => (FileSystemWriteToolV2)FileSystemWriteToolV2.Create(Env());
    private FileSystemEditToolV2 EditTool() => (FileSystemEditToolV2)FileSystemEditToolV2.Create(Env());
    private FileSystemBrowseToolV2 BrowseTool() => (FileSystemBrowseToolV2)FileSystemBrowseToolV2.Create(Env());

    private PersistentEnv Env() => new()
    {
        KVData = _kv,
        ToolRegistry = ToolRegistryMock.Object,
        Serializer = SerializerMock.Object,
        LocService = LocMock.Object,
        DebugOutput = DebugOutputMock.Object,
        Chat = TestChat,
        Agent = Agent.Create("TestAgent", "")
    };

    private static ToolInvocationContext Context(string json) => new()
    {
        ToolCallId = "call-1",
        ToolName = "tool",
        ArgumentsJson = json,
        RoundIndex = 0
    };

    private static string Args(object value) => Newtonsoft.Json.JsonConvert.SerializeObject(value);

    [Fact]
    public async Task Read_ReturnsFileContent()
    {
        var path = PathOf("note.txt");
        await File.WriteAllTextAsync(path, "hello world");

        var result = await ReadTool().ExecuteAsync(Context(Args(new { path })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("hello world");
        result.Content.Should().Contain("Encoding:");
    }

    [Fact]
    public async Task Read_MissingFile_ReturnsTargetNotFound()
    {
        var path = PathOf("missing.txt");

        var result = await ReadTool().ExecuteAsync(Context(Args(new { path })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.TargetNotFound);
        result.ErrorMessage.Should().Contain(path);
    }

    [Fact]
    public async Task Read_AccessDeniedByConfig_ReturnsAccessDenied()
    {
        var path = PathOf("secret.txt");
        await File.WriteAllTextAsync(path, "x");
        FileSystemConfigManager.Save(_kv, new FileSystemConfig { BanList = [".*"] });

        var result = await ReadTool().ExecuteAsync(Context(Args(new { path })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.AccessDenied);
    }

    [Fact]
    public async Task Read_PreCancelled_ThrowsInsteadOfReturningFailure()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => ReadTool().ExecuteAsync(
            Context(Args(new { path = PathOf("note.txt") })), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Write_UnsupportedEncoding_FailsWithoutSilentFallback()
    {
        var path = PathOf("note.txt");

        var result = await WriteTool().ExecuteAsync(
            Context(Args(new { path, content = "x", encoding = "gb18030" })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
        result.ErrorMessage.Should().Contain("gb18030");
        File.Exists(path).Should().BeFalse("参数非法时不得写入任何内容");
    }

    [Fact]
    public async Task Write_ThenRead_RoundTrips()
    {
        var path = PathOf("roundtrip.txt");

        var write = await WriteTool().ExecuteAsync(
            Context(Args(new { path, content = "line1\nline2", encoding = "utf-8" })), CancellationToken.None);
        write.Status.Should().Be(ToolResultStatus.Completed);

        var read = await ReadTool().ExecuteAsync(Context(Args(new { path })), CancellationToken.None);
        read.Status.Should().Be(ToolResultStatus.Completed);
        read.Content.Should().Contain("line1");
        read.Content.Should().Contain("line2");
    }

    [Fact]
    public async Task Write_PreCancelled_ThrowsAndWritesNothing()
    {
        var path = PathOf("cancelled.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => WriteTool().ExecuteAsync(
            Context(Args(new { path, content = "x" })), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task Edit_ReplacesRequestedOccurrence()
    {
        var path = PathOf("edit.txt");
        await File.WriteAllTextAsync(path, "alpha beta gamma");

        var result = await EditTool().ExecuteAsync(
            Context(Args(new { path, old_string = "beta", new_string = "BETA" })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        (await File.ReadAllTextAsync(path)).Should().Be("alpha BETA gamma");
    }

    [Fact]
    public async Task Edit_IdenticalStrings_ReturnsInvalidArguments()
    {
        var path = PathOf("edit.txt");
        await File.WriteAllTextAsync(path, "alpha");

        var result = await EditTool().ExecuteAsync(
            Context(Args(new { path, old_string = "alpha", new_string = "alpha" })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Browse_ListsFoldersAndFiles()
    {
        await File.WriteAllTextAsync(PathOf("a.txt"), "a");
        Directory.CreateDirectory(PathOf("sub"));

        var result = await BrowseTool().ExecuteAsync(
            Context(Args(new { path = _directory })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("[FILE] a.txt");
        result.Content.Should().Contain("[DIR]  sub");
    }

    [Fact]
    public async Task Browse_MissingDirectory_ReturnsTargetNotFound()
    {
        var path = PathOf("missing-dir");

        var result = await BrowseTool().ExecuteAsync(Context(Args(new { path })), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.TargetNotFound);
    }

    [Fact]
    public void AllFileSystemToolsImplementStructuredInterface()
    {
        ReadTool().Should().BeAssignableTo<IToolV3>();
        WriteTool().Should().BeAssignableTo<IToolV3>();
        EditTool().Should().BeAssignableTo<IToolV3>();
        BrowseTool().Should().BeAssignableTo<IToolV3>();
        new FileSystemOverviewToolV2().Should().BeAssignableTo<IToolV3>();
    }
}
