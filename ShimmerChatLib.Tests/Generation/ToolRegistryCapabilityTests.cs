using Microsoft.Extensions.Logging;
using ShimmerChatLib.Interface;

namespace ShimmerChatLib.Tests.Generation;

public class ToolRegistryCapabilityTests
{
    private sealed class RequiresInteractionTool : IAutoCreateToolV2
    {
        public static string NameKey => "test.requires_interaction";
        public static string DescriptionKey => "test.requires_interaction.desc";
        public static string[] CategoryKeys => [];

        public static IAutoCreateToolV2 Create(PersistentEnv env)
        {
            env.Capabilities.Require<IUserInteractionCapability>();
            return new RequiresInteractionTool();
        }

        public SharperLLM.FunctionCalling.Tool GetDefinition()
            => new() { name = "requires_interaction", description = "", parameters = [] };

        public Task<string> ExecuteAsync(string input) => Task.FromResult("ok");
    }

    private sealed class ThrowingTool : IAutoCreateToolV2
    {
        public static string NameKey => "test.throwing";
        public static string DescriptionKey => "test.throwing.desc";
        public static string[] CategoryKeys => [];

        public static IAutoCreateToolV2 Create(PersistentEnv env)
            => throw new InvalidOperationException("boom");

        public SharperLLM.FunctionCalling.Tool GetDefinition()
            => new() { name = "throwing", description = "", parameters = [] };

        public Task<string> ExecuteAsync(string input) => Task.FromResult("ok");
    }

    private sealed class NullReturningTool : IAutoCreateToolV2
    {
        public static string NameKey => "test.null";
        public static string DescriptionKey => "test.null.desc";
        public static string[] CategoryKeys => [];

        public static IAutoCreateToolV2 Create(PersistentEnv env) => null!;

        public SharperLLM.FunctionCalling.Tool GetDefinition()
            => new() { name = "null", description = "", parameters = [] };

        public Task<string> ExecuteAsync(string input) => Task.FromResult("ok");
    }

    private sealed class NotAutoCreateTool
    {
    }

    private static ToolRegistry CreateRegistry()
    {
        var loader = new Mock<IPluginLoaderService>();
        loader.Setup(l => l.GetImplementingTypes(It.IsAny<Type>())).Returns([]);
        return new ToolRegistry(loader.Object, Mock.Of<ILogger<ToolRegistry>>());
    }

    private static PersistentEnv CreateEnv(bool withInteraction)
    {
        var chat = new Chat { Name = "test" };
        var builder = new EnvironmentCapabilityBuilder();
        if (withInteraction)
            builder.Add<IUserInteractionCapability>(new RecordingInteractionCapability());

        return new PersistentEnv
        {
            KVData = Mock.Of<IKVDataService>(),
            ToolRegistry = Mock.Of<IToolRegistry>(),
            Serializer = Mock.Of<IPreGenerationNodeSerializer>(),
            LocService = Mock.Of<ILocService>(),
            DebugOutput = Mock.Of<IDebugOutputService>(),
            Chat = chat,
            Agent = Agent.Create("agent", ""),
            Context = new GenerationContext
            {
                Descriptor = new GenerationEnvironmentDescriptor(
                    GenerationOrigin.Test, chat.Guid, Guid.Empty, DisplayName: "factory test"),
                Capabilities = builder.Build()
            }
        };
    }

    private sealed class RecordingInteractionCapability : IUserInteractionCapability
    {
        public Task<ShimmerChatLib.Generation.ToolUi.ToolInteractionResult> RequestAsync(
            ShimmerChatLib.Generation.ToolUi.ToolInteractionRequest request,
            TimeSpan? timeout,
            CancellationToken ct)
            => Task.FromResult(new ShimmerChatLib.Generation.ToolUi.ToolInteractionResult
            {
                Outcome = ShimmerChatLib.Generation.ToolUi.ToolInteractionOutcome.Skipped
            });
    }

    [Fact]
    public void MissingCapability_ReturnsCapabilityUnavailable()
    {
        var result = CreateRegistry().TryCreateInstance(typeof(RequiresInteractionTool), CreateEnv(false));

        result.Status.Should().Be(ToolCreateStatus.CapabilityUnavailable);
        result.MissingCapability.Should().NotBeNull();
        result.MissingCapability!.Id.Should().Be("user-interaction");
        result.Error.Should().BeOfType<CapabilityUnavailableException>();
    }

    [Fact]
    public void CapabilityPresent_ReturnsTool()
    {
        var result = CreateRegistry().TryCreateInstance(typeof(RequiresInteractionTool), CreateEnv(true));

        result.Status.Should().Be(ToolCreateStatus.Ok);
        result.Tool.Should().BeOfType<RequiresInteractionTool>();
        result.Error.Should().BeNull();
    }

    [Fact]
    public void CreateThrows_ReturnsCreateFailedWithUnwrappedInner()
    {
        var result = CreateRegistry().TryCreateInstance(typeof(ThrowingTool), CreateEnv(true));

        result.Status.Should().Be(ToolCreateStatus.CreateFailed);
        result.Error.Should().BeOfType<InvalidOperationException>();
        result.Error!.Message.Should().Be("boom");
    }

    [Fact]
    public void CreateReturnsNull_ReturnsCreateFailed()
    {
        var result = CreateRegistry().TryCreateInstance(typeof(NullReturningTool), CreateEnv(true));

        result.Status.Should().Be(ToolCreateStatus.CreateFailed);
        result.Error.Should().NotBeNull();
    }

    [Fact]
    public void NotAutoCreate_ReturnsCreateFailed()
    {
        var result = CreateRegistry().TryCreateInstance(typeof(NotAutoCreateTool), CreateEnv(true));

        result.Status.Should().Be(ToolCreateStatus.NotAutoCreate);
        result.Error.Should().NotBeNull();
    }

    [Fact]
    public void UnknownTypeName_ReturnsTypeNotFound()
    {
        var result = CreateRegistry().TryCreateInstance("No.Such.Type", CreateEnv(true));

        result.Status.Should().Be(ToolCreateStatus.TypeNotFound);
    }
}
