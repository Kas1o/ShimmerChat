using SharperLLM.API;
using SharperLLM.FunctionCalling;
using SharperLLM.Util;
using ShimmerChatBuiltin.NodeBasic.PostGeneration;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.PostGeneration;

public class PostToolCallSuspensionTests
{
    private sealed class SuspendableTool : IToolV3, ISuspendableTool
    {
        public bool CanSuspend => true;

        public Tool GetDefinition() => new() { name = "ask", description = "", parameters = [] };

        public Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
            => Task.FromResult(ToolResult.Suspend(new ToolSuspension
            {
                ToolCallId = context.ToolCallId,
                ToolName = "ask",
                Request = new ToolInteractionRequest { ToolName = "ask", Title = "Q" }
            }));
    }

    private sealed class PlainTool : IToolV2
    {
        public Tool GetDefinition() => new() { name = "plain", description = "", parameters = [] };

        public Task<string> ExecuteAsync(string input) => Task.FromResult("ok");
    }

    private sealed class ProbeNode : IPostGenerationNode
    {
        public bool Executed { get; private set; }

        public Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            Executed = true;
            return Task.FromResult(PostNodeResult.SuccessResult());
        }
    }

    private static PostGenerationEnv CreateEnv(params IToolV2[] tools)
    {
        var chat = new Chat { Name = "test" };
        var persistent = new PersistentEnv
        {
            KVData = Mock.Of<IKVDataService>(),
            ToolRegistry = Mock.Of<IToolRegistry>(),
            Serializer = Mock.Of<IPreGenerationNodeSerializer>(),
            LocService = Mock.Of<ILocService>(),
            DebugOutput = Mock.Of<IDebugOutputService>(),
            Chat = chat,
            Agent = Agent.Create("agent", "")
        };

        var response = new ChatMessage
        {
            Content = "",
            toolCalls =
            [
                new ToolCall { id = "c1", name = tools.FirstOrDefault()?.GetDefinition().name ?? "ask", arguments = "{}" }
            ]
        };

        return new PostGenerationEnv(response, [], persistent, tools);
    }

    [Fact]
    public async Task Suspended_DoesNotWriteToolResult_AndSetsSuspension()
    {
        var env = CreateEnv(new SuspendableTool());
        var node = new PostToolCallNode();

        var result = await node.ExecuteAsync(new PostNodeExecutionContext(env));

        result.Success.Should().BeTrue();
        env.Suspension.Should().NotBeNull();
        env.Suspension!.ToolCallId.Should().Be("c1");
        env.Chat.Messages.Should().BeEmpty("a suspended call must not produce a tool_result");
    }

    [Fact]
    public async Task MultipleCallsWithSuspendableTool_DoNotExecuteAnyCall()
    {
        var env = CreateEnv(new SuspendableTool(), new PlainTool());
        env.ResponseMessage.toolCalls =
        [
            new ToolCall { id = "c1", name = "ask", arguments = "{}" },
            new ToolCall { id = "c2", name = "plain", arguments = "{}" }
        ];

        var node = new PostToolCallNode();
        var result = await node.ExecuteAsync(new PostNodeExecutionContext(env));

        result.Success.Should().BeTrue();
        env.Suspension.Should().BeNull();
        env.Chat.Messages.Should().HaveCount(2);
        env.Chat.Messages.Should().OnlyContain(m =>
            m.CurrentVersion!.Content!.Contains(ToolErrorCodes.SuspensionUnsupported));
    }

    [Fact]
    public async Task PostSequence_StopsAfterSuspension()
    {
        var env = CreateEnv(new SuspendableTool());
        var probe = new ProbeNode();
        var sequence = new PostSequenceNode
        {
            Children =
            [
                new PostGenerationNodeWrapper(new PostToolCallNode()),
                new PostGenerationNodeWrapper(probe)
            ]
        };

        var result = await sequence.ExecuteAsync(new PostNodeExecutionContext(env));

        result.Success.Should().BeTrue();
        env.Suspension.Should().NotBeNull();
        probe.Executed.Should().BeFalse("no post node may run after a suspension");
    }
}
