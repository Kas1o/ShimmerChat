using SharperLLM.Util;
using ShimmerChatBuiltin.CSharpScripting;
using ShimmerChatBuiltin.Tests.Generation.Nodes;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Tests.CSharpScripting;

/// <summary>
/// 前生成直接执行 C# 节点：真实修改本轮环境、额外 using / 顶层 using 声明、
/// 空脚本与编译/运行期失败、取消契约。
/// </summary>
public class CSharpScriptNodeTests : NodeTestBase
{
    public CSharpScriptNodeTests()
    {
        LocMock.Setup(l => l["node_err.csharp_script_code_empty"]).Returns("empty code");
        LocMock.Setup(l => l.Format("node_err.csharp_script_compile_failed", It.IsAny<object[]>()))
            .Returns((string _, object[] args) => $"compile failed: {args[0]}");
        LocMock.Setup(l => l.Format("node_err.csharp_script_runtime_failed", It.IsAny<object[]>()))
            .Returns((string _, object[] args) => $"runtime failed: {args[0]}");
    }

    [Fact]
    public async Task Execute_ModifiesPreGenerationEnvironment()
    {
        var context = CreateContext();
        context.Env.Transient.SharedState["before"] = "old";
        var wrapper = new PreGenerationNodeWrapper(new CSharpScriptNode
        {
            Code = """
                SharedState["seen"] = SharedState["before"];
                SharedState["answer"] = 42;
                Fragments.Add(new ContextSegment
                {
                    Message = new ChatMessage { Content = "injected" },
                    From = PromptBuilder.From.system
                });
                Api = null;
                SharedState["node_id"] = NodeId;
                """
        });

        var result = await wrapper.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.SharedState["seen"].Should().Be("old");
        context.Env.Transient.SharedState["answer"].Should().Be(42);
        context.Env.Transient.SharedState["node_id"].Should().Be(wrapper.Id);
        context.Env.Transient.Fragments.Should().ContainSingle()
            .Which.Message.Content.Should().Be("injected");
        context.Env.Transient.API.Should().BeNull();
    }

    [Fact]
    public async Task Execute_SupportsExtraImportsTopLevelAwaitAndUsingDeclaration()
    {
        var context = CreateContext();
        var node = new CSharpScriptNode
        {
            Usings = "System.Text.RegularExpressions",
            Code = """
                class DisposableProbe : IDisposable
                {
                    public bool Active => true;
                    public void Dispose() { }
                }

                using var probe = new DisposableProbe();
                await Task.Yield();
                SharedState["regex"] = Regex.IsMatch("abc123", "\\d+");
                SharedState["probe"] = probe.Active;
                """
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.SharedState["regex"].Should().Be(true);
        context.Env.Transient.SharedState["probe"].Should().Be(true);
    }

    [Fact]
    public async Task Execute_EmptyCode_FailsExplicitly()
    {
        var result = await new CSharpScriptNode { Code = "  \n\t " }.ExecuteAsync(CreateContext());

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
        result.Message.Should().Be("empty code");
    }

    [Fact]
    public async Task Execute_CompilationError_ReturnsDiagnosticsWithoutExecuting()
    {
        var context = CreateContext();
        var node = new CSharpScriptNode
        {
            Code = """
                SharedState["sideEffect"] = 1;
                MissingSymbol
                """
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CSharpScriptCompileError);
        result.Message.Should().Contain("compile failed:");
        result.Message.Should().Contain("CS0103");
        result.Details.Should().Contain("CS0103");
        context.Env.Transient.SharedState.Should().NotContainKey("sideEffect");
    }

    [Fact]
    public async Task Execute_RuntimeException_ReturnsStructuredFailureWithDetails()
    {
        var context = CreateContext();
        var node = new CSharpScriptNode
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
        var node = new CSharpScriptNode
        {
            Code = """throw new OperationCanceledException("internal timeout");"""
        };

        var result = await node.ExecuteAsync(CreateContext());

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CSharpScriptRuntimeError);
        result.Message.Should().Contain("internal timeout");
    }

    [Fact]
    public async Task Execute_PreCancelledToken_PropagatesAndDoesNotRunScript()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var env = new PreGenerationEnv(CreatePersistentEnv());
        var context = new PreNodeExecutionContext(env, cts.Token);
        var node = new CSharpScriptNode
        {
            Code = """SharedState["ran"] = true;"""
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.ExecuteAsync(context));

        env.Transient.SharedState.Should().NotContainKey("ran");
    }
}
