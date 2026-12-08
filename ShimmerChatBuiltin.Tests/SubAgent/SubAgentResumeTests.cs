using Newtonsoft.Json.Linq;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatBuiltin.SubAgent;
using ShimmerChatBuiltin.SubAgent.Sessions;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.SubAgent;

public class SubAgentResumeTests
{
    private sealed class ProbeNode : IPreGenerationNode
    {
        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
            => Task.FromResult(NodeResult.SuccessResult());
    }

    private readonly FakeKVDataService _kv = new();
    private readonly Mock<IPreGenerationNodeSerializer> _serializer = new();
    private readonly Mock<IToolRegistry> _toolRegistry = new();
    private readonly Mock<ILocService> _loc = new();
    private readonly Mock<IDebugOutputService> _debug = new();
    private readonly Guid _parentChat = Guid.NewGuid();
    private readonly Guid _parentAgent = Guid.NewGuid();

    private (SubAgentToolV2 Tool, SubAgentConfig Config) CreateTool()
    {
        _serializer.Setup(s => s.Deserialize(It.IsAny<string>()))
            .Returns(new PreGenerationNodeWrapper(new ProbeNode()));

        var config = new SubAgentConfig
        {
            Name = "probe",
            UseSharedPreset = false,
            ModifierTreeJson = "probe",
            InteractionPolicy = CapabilityPolicy.Consume
        };

        var tool = new SubAgentToolV2(
            _kv, _toolRegistry.Object, _parentChat, _parentAgent,
            _serializer.Object, _loc.Object, _debug.Object,
            parentContext: GenerationContext.CreateEmpty());

        tool.AddSubAgent(config);
        return (tool, config);
    }

    private SubAgentSession CreateWaitingSession(SubAgentConfig config, SubAgentPendingInteraction pending)
    {
        var assistant = SubAgentSessionMessages.FromPrompt(
            new ChatMessage
            {
                Content = "",
                toolCalls = [new ToolCall { id = pending.ToolCallId, name = "ask_user", arguments = "{}" }]
            },
            SharperLLM.Util.PromptBuilder.From.assistant);

        var started = SubAgentSessionStore.StartNew(
            _kv, _debug.Object, config, "resume test", assistant,
            _parentChat, _parentAgent,
            new SubAgentToolOptions { SharedChatGuid = true, SharedAgentGuid = true },
            config.InteractionPolicy);

        started.Scope.Should().NotBeNull();
        using (var scope = started.Scope!)
        {
            scope.Suspend(pending).Should().BeTrue();
            return scope.Session;
        }
    }

    private static SubAgentPendingInteraction Pending()
        => new()
        {
            InteractionId = Guid.NewGuid(),
            ToolCallId = "c1",
            Title = "Which?",
            Fields = [new SubAgentPendingField { Name = "answer", Kind = "LongText", Required = true }]
        };

    [Fact]
    public async Task WrongInteractionId_ReturnsErrorAndKeepsWaiting()
    {
        var (tool, config) = CreateTool();
        var pending = Pending();
        var session = CreateWaitingSession(config, pending);

        var result = await tool.ResumeAsync(
            session.Id.ToString(), Guid.NewGuid().ToString(),
            new JObject { ["answer"] = "x" }, "answered", null, CancellationToken.None);

        var envelope = JObject.Parse(result.Content!);
        envelope["ok"]!.Value<bool>().Should().BeFalse();
        envelope["code"]!.Value<string>().Should().Be(SubAgentToolV2.ErrorCodes.InvalidArguments);

        var loaded = SubAgentSessionStore.Load(_kv, _debug.Object, session.Id);
        loaded.Session!.Status.Should().Be(SubAgentSessionStatus.WaitingForInput);
    }

    [Fact]
    public async Task ValidAnswer_AppendsToolResultAndClearsPending()
    {
        var (tool, config) = CreateTool();
        var pending = Pending();
        var session = CreateWaitingSession(config, pending);

        await tool.ResumeAsync(
            session.Id.ToString(), pending.InteractionId.ToString(),
            new JObject { ["answer"] = "Postgres" }, "answered", null, CancellationToken.None);

        var loaded = SubAgentSessionStore.Load(_kv, _debug.Object, session.Id);
        loaded.Status.Should().Be(SubAgentSessionLoadStatus.Ok);
        loaded.Session!.PendingInteraction.Should().BeNull();

        var toolResult = loaded.Session.Messages.LastOrDefault(m => m.sender == Sender.ToolResult);
        toolResult.Should().NotBeNull();
        toolResult!.CurrentVersion!.id.Should().Be("c1");
        toolResult.CurrentVersion.Content.Should().Contain("Postgres");
    }

    [Fact]
    public async Task MissingAnswer_ReturnsValidationError()
    {
        var (tool, config) = CreateTool();
        var pending = Pending();
        var session = CreateWaitingSession(config, pending);

        var result = await tool.ResumeAsync(
            session.Id.ToString(), pending.InteractionId.ToString(),
            null, "answered", null, CancellationToken.None);

        var envelope = JObject.Parse(result.Content!);
        envelope["ok"]!.Value<bool>().Should().BeFalse();
        envelope["code"]!.Value<string>().Should().Be(SubAgentToolV2.ErrorCodes.InvalidArguments);
    }
}
