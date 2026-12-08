using Newtonsoft.Json;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Generation.Nodes;

public class ToolCapabilityNodeTests : NodeTestBase
{
    private sealed class CapabilityFailingRegistry : IToolRegistry
    {
        public IReadOnlyList<ToolMetadata> AllTools =>
        [
            new ToolMetadata("tool.ask_user", "tool.ask_user.desc", [], typeof(object))
        ];

        public ToolMetadata? FindByName(string name)
            => name == "tool.ask_user" ? AllTools[0] : null;

        public ToolMetadata? FindByTypeName(string typeName) => null;

        public IAutoCreateToolV2? CreateInstance(string typeName, PersistentEnv env) => null;

        public IAutoCreateToolV2? CreateInstance(Type type, PersistentEnv env) => null;

        public ToolCreateResult TryCreateInstance(string typeName, PersistentEnv env)
            => CapabilityMissing();

        public ToolCreateResult TryCreateInstance(Type type, PersistentEnv env)
            => CapabilityMissing();

        private static ToolCreateResult CapabilityMissing()
            => ToolCreateResult.CapabilityMissing(new CapabilityUnavailableException(
                typeof(IUserInteractionCapability),
                "test environment has no user interaction"));
    }

    private PersistentEnv CreateEnv(IToolRegistry registry)
        => new()
        {
            KVData = KvMock.Object,
            ToolRegistry = registry,
            Serializer = SerializerMock.Object,
            LocService = LocMock.Object,
            DebugOutput = DebugOutputMock.Object,
            Chat = TestChat,
            Agent = Agent.Create("TestAgent", ""),
            Context = new GenerationContext
            {
                Descriptor = new GenerationEnvironmentDescriptor(
                    GenerationOrigin.Provider, TestChat.Guid, Guid.Empty, DisplayName: "cron"),
                Capabilities = EnvironmentCapabilities.Empty
            }
        };

    [Fact]
    public async Task ToolInstantiate_CapabilityMissing_ReturnsCapabilityUnavailable()
    {
        var node = new ToolInstantiateNode { ToolTypeName = "Some.Tool" };
        var env = new PreGenerationEnv(CreateEnv(new CapabilityFailingRegistry()));

        var result = await node.ExecuteAsync(new PreNodeExecutionContext(env));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ToolCapabilityUnavailable);
    }

    [Fact]
    public async Task ToolPreset_CapabilityMissing_FailsInsteadOfSilentlySkipping()
    {
        var preset = new ToolPreset
        {
            Id = "p",
            Name = "p",
            IsDefault = true,
            EnabledToolTypeNames = ["tool.ask_user"]
        };

        KvMock.Setup(k => k.Read("ToolPresets", "__presets__"))
            .Returns(JsonConvert.SerializeObject(new List<ToolPreset> { preset }));

        var registry = new CapabilityFailingRegistry();
        var env = new PreGenerationEnv(CreateEnv(registry));
        var node = new ToolPresetNode();

        var result = await node.ExecuteAsync(new PreNodeExecutionContext(env));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ToolCapabilityUnavailable);
    }
}
