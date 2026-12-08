using Newtonsoft.Json.Linq;
using ShimmerChatBuiltin.SubAgent;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.SubAgent;

public class SubAgentInteractionPolicyTests
{
    private sealed class ProbeNode : IPreGenerationNode
    {
        public EnvironmentCapabilities? Capabilities { get; private set; }
        public GenerationEnvironmentDescriptor? Environment { get; private set; }

        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            Capabilities = context.Env.Persistent.Capabilities;
            Environment = context.Env.Persistent.Environment;
            return Task.FromResult(NodeResult.SuccessResult());
        }
    }

    private sealed class RecordingInteractionCapability : IUserInteractionCapability
    {
        public ToolInteractionRequest? LastRequest { get; private set; }

        public Task<ToolInteractionResult> RequestAsync(
            ToolInteractionRequest request, TimeSpan? timeout, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(new ToolInteractionResult
            {
                Outcome = ToolInteractionOutcome.Answered,
                Answer = new JObject { ["answer"] = "parent" }
            });
        }
    }

    private readonly FakeKVDataService _kv = new();
    private readonly Mock<IPreGenerationNodeSerializer> _serializer = new();
    private readonly Mock<IToolRegistry> _toolRegistry = new();
    private readonly Mock<ILocService> _loc = new();
    private readonly Mock<IDebugOutputService> _debug = new();
    private readonly Guid _parentChat = Guid.NewGuid();
    private readonly Guid _parentAgent = Guid.NewGuid();

    private (SubAgentToolV2 Tool, ProbeNode Probe, SubAgentConfig Config) CreateTool(
        CapabilityPolicy policy,
        GenerationContext? parentContext = null)
    {
        var probe = new ProbeNode();
        _serializer.Setup(s => s.Deserialize(It.IsAny<string>()))
            .Returns(new PreGenerationNodeWrapper(probe));

        var config = new SubAgentConfig
        {
            Name = "probe",
            UseSharedPreset = false,
            ModifierTreeJson = "probe",
            InteractionPolicy = policy
        };

        var tool = new SubAgentToolV2(
            _kv, _toolRegistry.Object, _parentChat, _parentAgent,
            _serializer.Object, _loc.Object, _debug.Object,
            parentContext: parentContext ?? GenerationContext.CreateEmpty());

        tool.AddSubAgent(config);
        return (tool, probe, config);
    }

    private static Task<ToolResult> CallAsync(SubAgentToolV2 tool)
        => tool.ExecuteAsync(new ToolInvocationContext
        {
            ToolCallId = "call-1",
            ToolName = "subagent_call",
            ArgumentsJson = """{"subagent":"probe","task":"t"}""",
            RoundIndex = 0
        }, CancellationToken.None);

    private static JObject Envelope(ToolResult result)
        => JObject.Parse(result.Content!);

    private static GenerationContext ParentContext(IUserInteractionCapability? interaction)
    {
        var builder = new EnvironmentCapabilityBuilder();
        if (interaction != null)
            builder.Add<IUserInteractionCapability>(interaction);

        return new GenerationContext
        {
            Descriptor = new GenerationEnvironmentDescriptor(
                GenerationOrigin.User, Guid.NewGuid(), Guid.NewGuid(), DisplayName: "parent"),
            Capabilities = builder.Build()
        };
    }

    [Fact]
    public async Task None_DoesNotAddInteractionCapability()
    {
        var (tool, probe, _) = CreateTool(CapabilityPolicy.None, ParentContext(new RecordingInteractionCapability()));

        await CallAsync(tool);

        probe.Capabilities!.Has<IUserInteractionCapability>().Should().BeFalse();
    }

    [Fact]
    public async Task Passthrough_WrapsParentCapabilityAndAddsSourceLabel()
    {
        var parentCapability = new RecordingInteractionCapability();
        var (tool, probe, _) = CreateTool(CapabilityPolicy.Passthrough, ParentContext(parentCapability));

        await CallAsync(tool);

        var capability = probe.Capabilities!.Require<IUserInteractionCapability>();
        capability.Should().BeOfType<ForwardingInteractionCapability>();

        var result = await capability.RequestAsync(
            new ToolInteractionRequest { ToolName = "ask_user", Title = "Q" },
            null, CancellationToken.None);

        result.Outcome.Should().Be(ToolInteractionOutcome.Answered);
        parentCapability.LastRequest!.SourceLabel.Should().Be("probe");
    }

    [Fact]
    public async Task Passthrough_WithoutParentCapability_ReturnsCapabilityUnavailable()
    {
        var (tool, probe, _) = CreateTool(CapabilityPolicy.Passthrough, GenerationContext.CreateEmpty());

        var envelope = Envelope(await CallAsync(tool));

        envelope["ok"]!.Value<bool>().Should().BeFalse();
        envelope["code"]!.Value<string>().Should().Be(SubAgentToolV2.ErrorCodes.CapabilityUnavailable);
        probe.Capabilities.Should().BeNull("the tree must not execute when the child context cannot be built");
    }

    [Fact]
    public async Task NodeSubAgent_Consume_IsRejectedBeforeTreeExecution()
    {
        var config = new SubAgentConfig
        {
            Name = "probe",
            UseSharedPreset = false,
            ModifierTreeJson = "probe",
            InteractionPolicy = CapabilityPolicy.Consume
        };

        _kv.Write("SubAgent", "configs", Newtonsoft.Json.JsonConvert.SerializeObject(new[] { config }));
        var probe = new ProbeNode();
        _serializer.Setup(s => s.Deserialize(It.IsAny<string>()))
            .Returns(new PreGenerationNodeWrapper(probe));

        var persistent = new PersistentEnv
        {
            KVData = _kv,
            ToolRegistry = _toolRegistry.Object,
            Serializer = _serializer.Object,
            LocService = _loc.Object,
            DebugOutput = _debug.Object,
            Chat = new Chat { Name = "parent" },
            Agent = Agent.Create("agent", ""),
            Context = GenerationContext.CreateEmpty()
        };

        var env = new PreGenerationEnv(persistent);
        var node = new SubAgentNode { ConfigGuid = config.Guid.ToString() };

        var result = await node.ExecuteAsync(new PreNodeExecutionContext(env));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CapabilityPolicyUnsupported);
        probe.Capabilities.Should().BeNull();
    }

    [Fact]
    public async Task Consume_AddsSuspendingCapability()
    {
        var (tool, probe, _) = CreateTool(CapabilityPolicy.Consume, GenerationContext.CreateEmpty());

        await CallAsync(tool);

        var capability = probe.Capabilities!.Require<IUserInteractionCapability>();
        capability.Should().BeOfType<SuspendingInteractionCapability>();

        var result = await capability.RequestAsync(
            new ToolInteractionRequest { ToolName = "ask_user", Title = "Q" },
            null, CancellationToken.None);

        result.Outcome.Should().Be(ToolInteractionOutcome.Suspended);
    }
}
