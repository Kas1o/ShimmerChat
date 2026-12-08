using Microsoft.Extensions.Logging;
using ShimmerChat.Singletons;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

public class GenerationEnvironmentTests
{
    private sealed class FakeKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _values = new();

        public string? Read(string spaceId, string key)
            => _values.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _values[(spaceId, key)] = value;
    }

    private sealed class ProbeNode : IPreGenerationNode
    {
        public PersistentEnv? Persistent { get; private set; }

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            Persistent = context.Env.Persistent;
            return Task.FromResult(NodeResult.SuccessResult());
        }
    }

    private static GenerationManagerV2 CreateManager(
        FakeKV kv, ProbeNode probe, out Mock<IToolInteractionService> interactions)
    {
        var serializer = new Mock<IPreGenerationNodeSerializer>();
        serializer.Setup(s => s.DeserializeTree("probe"))
            .Returns(NodeDeserializationResult.Ok(new PreGenerationNodeWrapper(probe)));
        serializer.Setup(s => s.Serialize(It.IsAny<PreGenerationNodeWrapper>())).Returns("{}");

        interactions = new Mock<IToolInteractionService>();

        return new GenerationManagerV2(
            kv,
            Mock.Of<IToolRegistry>(),
            serializer.Object,
            Mock.Of<IPostGenerationManagerService>(),
            Mock.Of<ILocService>(),
            Mock.Of<IDebugOutputService>(),
            Mock.Of<IImageAttachmentService>(),
            Mock.Of<IMessageStoreService>(),
            interactions.Object,
            Mock.Of<IVectorStoreService>(),
            Mock.Of<ILogger<GenerationManagerV2>>(),
            Mock.Of<IServiceProvider>());
    }

    private static Agent CreateAgent()
    {
        var agent = Agent.Create("agent", "");
        agent.PreGenerationTreeJson = "probe";
        return agent;
    }

    [Fact]
    public async Task UserBuild_HasInteractionCapability_AndLegacyField()
    {
        var kv = new FakeKV();
        var probe = new ProbeNode();
        var manager = CreateManager(kv, probe, out var interactions);
        var chat = new Chat { Name = "chat" };
        var agent = CreateAgent();

        await manager.BuildEnvironment(agent, chat, CancellationToken.None);

        probe.Persistent!.Capabilities.Has<IUserInteractionCapability>().Should().BeTrue();
        probe.Persistent.Interactions.Should().BeSameAs(interactions.Object);
        probe.Persistent.Environment.Origin.Should().Be(GenerationOrigin.User);
    }

    [Fact]
    public async Task ProviderContext_HasNoInteractionCapability_AndNoLegacyField()
    {
        var kv = new FakeKV();
        var probe = new ProbeNode();
        var manager = CreateManager(kv, probe, out _);
        var chat = new Chat { Name = "cron" };
        var agent = CreateAgent();
        var context = new GenerationContext
        {
            Descriptor = new GenerationEnvironmentDescriptor(
                GenerationOrigin.Provider, chat.Guid, agent.Guid, "evt", "Morning"),
            Capabilities = EnvironmentCapabilities.Empty
        };

        await manager.BuildEnvironment(agent, chat, context, CancellationToken.None);

        probe.Persistent!.Capabilities.Has<IUserInteractionCapability>().Should().BeFalse();
        probe.Persistent.Interactions.Should().BeNull();
        probe.Persistent.Environment.Origin.Should().Be(GenerationOrigin.Provider);
        probe.Persistent.Environment.DisplayName.Should().Be("Morning");
    }
}
