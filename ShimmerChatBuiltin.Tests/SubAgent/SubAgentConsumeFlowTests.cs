using Newtonsoft.Json.Linq;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatBuiltin.SubAgent;
using ShimmerChatBuiltin.SubAgent.Sessions;
using ShimmerChatLib.Generation.ToolUi;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.SubAgent;

public class SubAgentConsumeFlowTests
{
    private sealed class ApiProvidingProbe(IChatCompletionClient client) : IPreGenerationNode
    {
        public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            context.Env.Transient.API = new APISetting
            {
                ChatClient = client,
                SupportsStreaming = true,
                SupportsToolCalling = true
            };
            return Task.FromResult(NodeResult.SuccessResult());
        }
    }

    private sealed class OneResponseClient : IChatCompletionClient
    {
        private static ResponseEx Response() => new()
        {
            Body = new ChatMessage
            {
                Content = "",
                toolCalls =
                [
                    new ToolCall { id = "ask-1", name = "ask_user", arguments = """{"question":"Q"}""" }
                ]
            },
            FinishReason = FinishReason.Stop
        };

        public async IAsyncEnumerable<ResponseEx> GenerateStreamAsync(
            PromptBuilder pb, CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return Response();
        }

        public Task<ResponseEx> GenerateAsync(PromptBuilder pb)
            => Task.FromResult(Response());
    }

    private sealed class TwoResponseClient : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ResponseEx> GenerateStreamAsync(
            PromptBuilder pb, CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            _calls++;
            yield return _calls == 1
                ? new ResponseEx
                {
                    Body = new ChatMessage
                    {
                        Content = "",
                        toolCalls = [new ToolCall { id = "ask-1", name = "ask_user", arguments = """{"question":"Q"}""" }]
                    },
                    FinishReason = FinishReason.Stop
                }
                : new ResponseEx
                {
                    Body = new ChatMessage { Content = "done" },
                    FinishReason = FinishReason.Stop
                };
        }

        public Task<ResponseEx> GenerateAsync(PromptBuilder pb)
            => throw new NotSupportedException("streaming is used in this test");
    }

    private sealed class TwoPhasePostManager : IPostGenerationManagerService
    {
        private int _calls;

        public Task<PostPipelineResult> ExecuteAsync(
            Agent agent, ChatMessage responseMessage, IReadOnlyList<ContextSegment> preFragments,
            PersistentEnv persistentEnv, PostPipelineContext? roundContext = null,
            CancellationToken ct = default, PipelineTreeOverrides? overrides = null)
        {
            _calls++;
            if (_calls == 1)
            {
                return Task.FromResult(new PostPipelineResult
                {
                    Success = true,
                    ResponseMessage = responseMessage,
                    LoopDirective = PostLoopDirective.Stop,
                    Suspension = new ToolSuspension
                    {
                        ToolCallId = "ask-1",
                        ToolName = "ask_user",
                        Request = new ToolInteractionRequest
                        {
                            ToolName = "ask_user",
                            Title = "Q",
                            Form = ToolUiForm.Ask("Q", ["A", "B"], allowFreeText: false)
                        }
                    }
                });
            }

            return Task.FromResult(new PostPipelineResult
            {
                Success = true,
                ResponseMessage = responseMessage,
                LoopDirective = PostLoopDirective.Stop
            });
        }
    }

    private sealed class SuspendingPostManager : IPostGenerationManagerService
    {
        public Task<PostPipelineResult> ExecuteAsync(
            Agent agent, ChatMessage responseMessage, IReadOnlyList<ContextSegment> preFragments,
            PersistentEnv persistentEnv, PostPipelineContext? roundContext = null,
            CancellationToken ct = default, PipelineTreeOverrides? overrides = null)
            => Task.FromResult(new PostPipelineResult
            {
                Success = true,
                ResponseMessage = responseMessage,
                LoopDirective = PostLoopDirective.Stop,
                Suspension = new ToolSuspension
                {
                    ToolCallId = "ask-1",
                    ToolName = "ask_user",
                    Request = new ToolInteractionRequest
                    {
                        ToolName = "ask_user",
                        Title = "Q",
                        Form = ToolUiForm.Ask("Q", ["A", "B"], allowFreeText: false)
                    }
                }
            });
    }

    private readonly FakeKVDataService _kv = new();
    private readonly Mock<IPreGenerationNodeSerializer> _serializer = new();
    private readonly Mock<IToolRegistry> _toolRegistry = new();
    private readonly Mock<ILocService> _loc = new();
    private readonly Mock<IDebugOutputService> _debug = new();
    private readonly Guid _parentChat = Guid.NewGuid();
    private readonly Guid _parentAgent = Guid.NewGuid();

    private SubAgentToolV2 CreateTool(
        IChatCompletionClient client, IPostGenerationManagerService postManager)
    {
        _serializer.Setup(s => s.Deserialize(It.IsAny<string>()))
            .Returns(new PreGenerationNodeWrapper(new ApiProvidingProbe(client)));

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
            postManager,
            parentContext: GenerationContext.CreateEmpty());

        tool.AddSubAgent(config);
        return tool;
    }

    [Fact]
    public async Task Consume_SuspendsAndReturnsWaitingEnvelope()
    {
        var tool = CreateTool(new OneResponseClient(), new SuspendingPostManager());

        var result = await tool.ExecuteAsync(new ToolInvocationContext
        {
            ToolCallId = "call-1",
            ToolName = "subagent_call",
            ArgumentsJson = """{"subagent":"probe","task":"t"}""",
            RoundIndex = 0
        }, CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        var envelope = JObject.Parse(result.Content!);
        envelope["ok"]!.Value<bool>().Should().BeTrue(envelope.ToString());
        envelope["status"]!.Value<string>().Should().Be("waiting_for_input");
        envelope["interaction_id"].Should().NotBeNull();
        envelope["question"]!["title"]!.Value<string>().Should().Be("Q");

        var sessionId = Guid.Parse(envelope["session_id"]!.Value<string>()!);
        var loaded = SubAgentSessionStore.Load(_kv, _debug.Object, sessionId);
        loaded.Status.Should().Be(SubAgentSessionLoadStatus.Ok);
        loaded.Session!.Status.Should().Be(SubAgentSessionStatus.WaitingForInput);
        loaded.Session.PendingInteraction.Should().NotBeNull();
        loaded.Session.PendingInteraction!.ToolCallId.Should().Be("ask-1");
    }

    [Fact]
    public async Task Consume_Resume_CompletesTheSubAgent()
    {
        var tool = CreateTool(new TwoResponseClient(), new TwoPhasePostManager());

        var first = await tool.ExecuteAsync(new ToolInvocationContext
        {
            ToolCallId = "call-1",
            ToolName = "subagent_call",
            ArgumentsJson = """{"subagent":"probe","task":"t"}""",
            RoundIndex = 0
        }, CancellationToken.None);

        var waiting = JObject.Parse(first.Content!);
        waiting["status"]!.Value<string>().Should().Be("waiting_for_input");
        var sessionId = waiting["session_id"]!.Value<string>()!;
        var interactionId = waiting["interaction_id"]!.Value<string>()!;

        var resumed = await tool.ResumeAsync(
            sessionId, interactionId,
            new JObject { ["choice"] = "A" }, "answered", null, CancellationToken.None);

        var envelope = JObject.Parse(resumed.Content!);
        envelope["ok"]!.Value<bool>().Should().BeTrue(envelope.ToString());
        envelope["status"]!.Value<string>().Should().Be("completed");
        envelope["output"]!.Value<string>().Should().Be("done");

        var loaded = SubAgentSessionStore.Load(_kv, _debug.Object, Guid.Parse(sessionId));
        loaded.Session!.Status.Should().Be(SubAgentSessionStatus.Completed);
        loaded.Session.PendingInteraction.Should().BeNull();
    }
}
