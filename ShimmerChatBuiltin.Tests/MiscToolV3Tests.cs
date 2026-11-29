using ShimmerChatBuiltin.Tests.Generation.Nodes;
using ShimmerChatBuiltin.Tests.SubAgent;
using ShimmerChatBuiltin.Variable;

namespace ShimmerChatBuiltin.Tests;

/// <summary>
/// 小型工具迁移到 IToolV3 后的契约：结构化失败码 + 参数不再被静默修正。
/// </summary>
public class MiscToolV3Tests : NodeTestBase
{
    private readonly FakeKVDataService _kv = new();

    private PersistentEnv Env(Chat? chat = null) => new()
    {
        KVData = _kv,
        ToolRegistry = ToolRegistryMock.Object,
        Serializer = SerializerMock.Object,
        LocService = LocMock.Object,
        DebugOutput = DebugOutputMock.Object,
        Chat = chat ?? TestChat,
        Agent = Agent.Create("TestAgent", "")
    };

    private static ToolInvocationContext Context(object args) => new()
    {
        ToolCallId = "call-1",
        ToolName = "tool",
        ArgumentsJson = Newtonsoft.Json.JsonConvert.SerializeObject(args),
        RoundIndex = 0
    };

    // ---- set_chat_name ----

    [Fact]
    public async Task SetChatName_PersistsName()
    {
        var chat = new Chat { Name = "old" };
        var tool = (SetChatNameToolV2)SetChatNameToolV2.Create(Env(chat));

        var result = await tool.ExecuteAsync(Context(new { name = "new" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        chat.Name.Should().Be("new");
        _kv.Read("Chats", chat.Guid.ToString()).Should().NotBeNull();
    }

    [Fact]
    public async Task SetChatName_MissingName_ReturnsInvalidArguments()
    {
        var tool = (SetChatNameToolV2)SetChatNameToolV2.Create(Env());

        var result = await tool.ExecuteAsync(Context(new { name = "  " }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
    }

    // ---- VariableTool ----

    [Fact]
    public async Task Variable_SetThenGet_RoundTrips()
    {
        var tool = (VariableToolV2)VariableToolV2.Create(Env());

        var set = await tool.ExecuteAsync(
            Context(new { action = "set", name = "score", value = "42", type = "int" }),
            CancellationToken.None);
        set.Status.Should().Be(ToolResultStatus.Completed);

        var get = await tool.ExecuteAsync(
            Context(new { action = "get", name = "score" }), CancellationToken.None);

        get.Status.Should().Be(ToolResultStatus.Completed);
        get.Content.Should().Contain("score");
        get.Content.Should().Contain("42");
    }

    [Fact]
    public async Task Variable_ConversionFailure_ReturnsInvalidArguments()
    {
        var tool = (VariableToolV2)VariableToolV2.Create(Env());

        var result = await tool.ExecuteAsync(
            Context(new { action = "set", name = "score", value = "not-a-number", type = "int" }),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Variable_UnknownAction_ReturnsInvalidArguments()
    {
        var tool = (VariableToolV2)VariableToolV2.Create(Env());

        var result = await tool.ExecuteAsync(
            Context(new { action = "explode" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
    }

    // ---- EvalCsharp ----

    [Fact]
    public async Task EvalCsharp_ReturnsValue()
    {
        var tool = (InvokeCSharpV2)InvokeCSharpV2.Create(Env());

        var result = await tool.ExecuteAsync(
            Context(new { code = "40 + 2", @using = "" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("42");
    }

    [Fact]
    public async Task EvalCsharp_CompilationError_ReturnsCompilationErrorCode()
    {
        var tool = (InvokeCSharpV2)InvokeCSharpV2.Create(Env());

        var result = await tool.ExecuteAsync(
            Context(new { code = "var x = ;", @using = "" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.CodeCompilationError);
    }

    [Fact]
    public async Task EvalCsharp_RuntimeError_ReturnsExecutionErrorCode()
    {
        var tool = (InvokeCSharpV2)InvokeCSharpV2.Create(Env());

        var result = await tool.ExecuteAsync(
            Context(new { code = "int.Parse(\"not-a-number\")", @using = "" }),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.CodeExecutionError);
        result.Details.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task EvalCsharp_PreCancelled_ThrowsInsteadOfReturningFailure()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var tool = (InvokeCSharpV2)InvokeCSharpV2.Create(Env());
        var act = () => tool.ExecuteAsync(
            Context(new { code = "1 + 1", @using = "" }), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
