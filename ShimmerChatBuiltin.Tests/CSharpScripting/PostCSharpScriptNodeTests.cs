using SharperLLM.Util;
using ShimmerChatBuiltin.CSharpScripting;
using ShimmerChatBuiltin.Tests.PostGeneration;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.CSharpScripting;

/// <summary>
/// 后生成直接执行 C# 节点：改写响应与循环状态、替换完整响应消息、直接操作对话并落库、
/// 空脚本与编译/运行期失败、取消契约。
/// </summary>
public class PostCSharpScriptNodeTests : PostNodeTestBase
{
    public PostCSharpScriptNodeTests()
    {
        LocMock.Setup(l => l["node_err.csharp_script_code_empty"]).Returns("empty code");
        LocMock.Setup(l => l.Format("node_err.csharp_script_compile_failed", It.IsAny<object[]>()))
            .Returns((string _, object[] args) => $"compile failed: {args[0]}");
        LocMock.Setup(l => l.Format("node_err.csharp_script_runtime_failed", It.IsAny<object[]>()))
            .Returns((string _, object[] args) => $"runtime failed: {args[0]}");
    }

    [Fact]
    public async Task Execute_ModifiesResponseLoopAndSharedState()
    {
        var preFragments = new[]
        {
            new ContextSegment
            {
                Message = new ChatMessage { Content = "pre fragment" },
                From = PromptBuilder.From.system
            }
        };
        var context = CreateContext(
            new ChatMessage { Content = "original" },
            preFragments: preFragments,
            sharedState: new Dictionary<string, object>());
        var node = new PostCSharpScriptNode
        {
            Code = """
                SharedState["fragment"] = PreFragments[0].Message.Content;
                SharedState["round"] = RoundIndex;
                ResponseText = "rewritten";
                LoopDirective = PostLoopDirective.Continue;
                ToolCallsHandled = true;
                ChatMutated = true;
                """
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.ResponseText.Should().Be("rewritten");
        context.Env.LoopDirective.Should().Be(PostLoopDirective.Continue);
        context.Env.ToolCallsHandled.Should().BeTrue();
        context.Env.ChatMutated.Should().BeTrue();
        context.Env.SharedState["fragment"].Should().Be("pre fragment");
        context.Env.SharedState["round"].Should().Be(0);
    }

    [Fact]
    public async Task Execute_ReplacesWholeResponseMessage()
    {
        var context = CreateContext(new ChatMessage { Content = "original" });
        var node = new PostCSharpScriptNode
        {
            Code = """
                ResponseMessage = new ChatMessage { Content = "replacement" };
                SharedState["text"] = ResponseText;
                """
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.ResponseMessage.Content.Should().Be("replacement");
        context.Env.ResponseText.Should().Be("replacement");
        context.Env.SharedState["text"].Should().Be("replacement");
    }

    [Fact]
    public async Task Execute_CanAppendMessageThroughPostChatAndPersist()
    {
        var context = CreateContext(new ChatMessage { Content = "original" });
        var node = new PostCSharpScriptNode
        {
            Code = """
                PostChat.Append(Env, new ChatMessage { Content = "from script" }, Sender.System);
                """
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.ChatMutated.Should().BeTrue();
        context.Env.Chat.Messages.Should().Contain(m => m.Content == "from script" && m.sender == Sender.System);
        StoreMock.Verify(s => s.InsertMessage(TestChat.Guid, It.IsAny<Message>()), Times.Once);
    }

    [Fact]
    public async Task Execute_EmptyCode_FailsExplicitly()
    {
        var context = CreateContext(new ChatMessage { Content = "original" });

        var result = await new PostCSharpScriptNode { Code = "" }.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
        result.Message.Should().Be("empty code");
        context.Env.ResponseText.Should().Be("original");
    }

    [Fact]
    public async Task Execute_CompilationError_ReturnsDiagnosticsWithoutExecuting()
    {
        var context = CreateContext(new ChatMessage { Content = "original" });
        var node = new PostCSharpScriptNode
        {
            Code = """
                ResponseText = "changed";
                MissingSymbol
                """
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CSharpScriptCompileError);
        result.Message.Should().Contain("compile failed:");
        result.Message.Should().Contain("CS0103");
        result.Details.Should().Contain("CS0103");
        context.Env.ResponseText.Should().Be("original");
    }

    [Fact]
    public async Task Execute_RuntimeException_ReturnsStructuredFailureWithDetails()
    {
        var context = CreateContext(new ChatMessage { Content = "original" });
        var node = new PostCSharpScriptNode
        {
            Code = """throw new InvalidOperationException("boom");"""
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CSharpScriptRuntimeError);
        result.Message.Should().Be("runtime failed: boom");
        result.Details.Should().Contain("InvalidOperationException");
        result.Details.Should().Contain("boom");
    }

    [Fact]
    public async Task Execute_ScriptCancellationException_IsRuntimeFailureWhenTokenIsLive()
    {
        var context = CreateContext(new ChatMessage { Content = "original" });
        var node = new PostCSharpScriptNode
        {
            Code = """throw new OperationCanceledException("internal timeout");"""
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CSharpScriptRuntimeError);
        result.Message.Should().Contain("internal timeout");
    }

    [Fact]
    public async Task Execute_PreCancelledToken_PropagatesAndDoesNotRunScript()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var context = CreateContext(new ChatMessage { Content = "original" });
        var cancelled = new PostNodeExecutionContext(context.Env, cts.Token);
        var node = new PostCSharpScriptNode
        {
            Code = """ResponseText = "changed";"""
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.ExecuteAsync(cancelled));

        context.Env.ResponseText.Should().Be("original");
    }
}
