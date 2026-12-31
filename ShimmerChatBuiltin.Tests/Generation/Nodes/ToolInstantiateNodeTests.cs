namespace ShimmerChatBuiltin.Tests.Generation.Nodes;

public class ToolInstantiateNodeTests : NodeTestBase
{
    private PersistentEnv CreateEnvWithRegistry(StubToolRegistry registry)
    {
        return new PersistentEnv
        {
            KVData = KvMock.Object,
            ToolRegistry = registry,
            Serializer = SerializerMock.Object,
            LocService = LocMock.Object,
            DebugOutput = DebugOutputMock.Object,
            Chat = new Chat { Name = "TestChat" },
            Agent = Agent.Create("TestAgent", "")
        };
    }

    [Fact]
    public async Task EmptyTypeName_ReturnsFailure()
    {
        var node = new ToolInstantiateNode { ToolTypeName = "" };
        var env = new PreGenerationEnv(CreateEnvWithRegistry(new StubToolRegistry()));
        var result = await node.ExecuteAsync(new PreNodeExecutionContext(env));
        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ToolNotFound);
    }

    [Fact]
    public async Task ValidType_CreatesAndAdds()
    {
        var stubTool = new StubAutoCreateToolV2("valid_tool");
        var registry = new StubToolRegistry()
            .SetInstance("Valid.Tool.Type", stubTool);
        var node = new ToolInstantiateNode { ToolTypeName = "Valid.Tool.Type" };
        var env = new PreGenerationEnv(CreateEnvWithRegistry(registry));
        var ctx = new PreNodeExecutionContext(env);

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.Transient.Tools.Should().HaveCount(1);
        ctx.Env.Transient.Tools[0].Should().Be(stubTool);
    }

    [Fact]
    public async Task InvalidType_ReturnsFailure()
    {
        var registry = new StubToolRegistry();
        var node = new ToolInstantiateNode { ToolTypeName = "Bad.Type" };
        var env = new PreGenerationEnv(CreateEnvWithRegistry(registry));

        var result = await node.ExecuteAsync(new PreNodeExecutionContext(env));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ToolNotFound);
    }

    [Fact]
    public async Task CreateReturnsNull_ReturnsFailure()
    {
        var registry = new StubToolRegistry();
        var node = new ToolInstantiateNode { ToolTypeName = "Null.Type" };
        var env = new PreGenerationEnv(CreateEnvWithRegistry(registry));

        var result = await node.ExecuteAsync(new PreNodeExecutionContext(env));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ToolNotFound);
    }

    [Fact]
    public async Task ExplicitShellToolNodes_EachAddOnlyItsOwnTool()
    {
        var registry = new StubToolRegistry()
            .SetInstance("ShimmerChatBuiltin.Shell.RunPowerShellTool", new ShimmerChatBuiltin.Shell.RunPowerShellTool())
            .SetInstance("ShimmerChatBuiltin.Shell.ShellTerminateTool", new ShimmerChatBuiltin.Shell.ShellTerminateTool())
            .SetInstance("ShimmerChatBuiltin.Shell.ShellWaitTool", new ShimmerChatBuiltin.Shell.ShellWaitTool());
        var env = new PreGenerationEnv(CreateEnvWithRegistry(registry));
        var ctx = new PreNodeExecutionContext(env);

        foreach (var typeName in new[]
                 {
                     "ShimmerChatBuiltin.Shell.RunPowerShellTool",
                     "ShimmerChatBuiltin.Shell.ShellTerminateTool",
                     "ShimmerChatBuiltin.Shell.ShellWaitTool"
                 })
        {
            var result = await new ToolInstantiateNode { ToolTypeName = typeName }.ExecuteAsync(ctx);
            result.Success.Should().BeTrue(typeName);
        }

        ctx.Env.Transient.Tools.Select(t => t.GetDefinition().name)
            .Should().Equal("run_powershell", "shell_terminate", "shell_wait");
    }
}
