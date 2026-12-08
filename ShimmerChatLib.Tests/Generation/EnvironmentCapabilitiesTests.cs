using ShimmerChatLib.Generation.ToolUi;

namespace ShimmerChatLib.Tests.Generation;

public class EnvironmentCapabilitiesTests
{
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
                Answer = new Newtonsoft.Json.Linq.JObject { ["answer"] = "ok" }
            });
        }
    }

    private sealed class CustomCapability : IEnvironmentCapability
    {
    }

    private static GenerationContext ContextWith(params object[] capabilities)
    {
        var builder = new EnvironmentCapabilityBuilder();
        foreach (var capability in capabilities)
        {
            switch (capability)
            {
                case IUserInteractionCapability interaction:
                    builder.Add<IUserInteractionCapability>(interaction);
                    break;
                case CustomCapability custom:
                    builder.Add<CustomCapability>(custom);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported test capability {capability.GetType()}");
            }
        }

        return new GenerationContext
        {
            Descriptor = new GenerationEnvironmentDescriptor(
                GenerationOrigin.Test, Guid.NewGuid(), Guid.NewGuid(), DisplayName: "test"),
            Capabilities = builder.Build()
        };
    }

    [Fact]
    public void AddThenRequire_ReturnsImplementation()
    {
        var implementation = new RecordingInteractionCapability();
        var context = ContextWith(implementation);

        context.Capabilities.Require<IUserInteractionCapability>().Should().BeSameAs(implementation);
        context.Capabilities.Has<IUserInteractionCapability>().Should().BeTrue();
        context.Capabilities.AvailableTypes.Should().Contain(typeof(IUserInteractionCapability));
    }

    [Fact]
    public void TryGetMissing_ReturnsFalse()
    {
        var context = GenerationContext.CreateEmpty();

        context.Capabilities.TryGet<IUserInteractionCapability>(out var value).Should().BeFalse();
        value.Should().BeNull();
        context.Capabilities.Has<CustomCapability>().Should().BeFalse();
    }

    [Fact]
    public void RequireMissing_ThrowsWithDescriptor()
    {
        var context = GenerationContext.CreateEmpty();

        var act = () => context.Capabilities.Require<IUserInteractionCapability>();

        var exception = act.Should().Throw<CapabilityUnavailableException>().Which;
        exception.CapabilityType.Should().Be(typeof(IUserInteractionCapability));
        exception.Descriptor.Id.Should().Be("user-interaction");
        exception.Descriptor.NameKey.Should().Be("capability.user_interaction");
    }

    [Fact]
    public void DuplicateRegistration_Throws()
    {
        var builder = new EnvironmentCapabilityBuilder()
            .Add<IUserInteractionCapability>(new RecordingInteractionCapability());

        var act = () => builder.Add<IUserInteractionCapability>(new RecordingInteractionCapability());

        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Fact]
    public void Build_IsSnapshot_NotLiveView()
    {
        var builder = new EnvironmentCapabilityBuilder();
        var first = builder.Build();

        builder.Add<CustomCapability>(new CustomCapability());
        var second = builder.Build();

        first.Has<CustomCapability>().Should().BeFalse();
        second.Has<CustomCapability>().Should().BeTrue();
    }

    [Fact]
    public async Task DeriveNone_HasNoInteractionCapability()
    {
        var parent = ContextWith(new RecordingInteractionCapability());

        var child = GenerationContextFactory.DeriveForSubAgent(
            parent,
            new GenerationEnvironmentDescriptor(GenerationOrigin.SubAgent, Guid.NewGuid(), Guid.NewGuid(), DisplayName: "child"),
            CapabilityPolicy.None,
            "child");

        child.Capabilities.Has<IUserInteractionCapability>().Should().BeFalse();
    }

    [Fact]
    public async Task DerivePassthrough_WrapsParentAndAddsSource()
    {
        var parentCapability = new RecordingInteractionCapability();
        var parent = ContextWith(parentCapability);
        var child = GenerationContextFactory.DeriveForSubAgent(
            parent,
            new GenerationEnvironmentDescriptor(GenerationOrigin.SubAgent, Guid.NewGuid(), Guid.NewGuid(), DisplayName: "researcher"),
            CapabilityPolicy.Passthrough,
            "researcher");

        var capability = child.Capabilities.Require<IUserInteractionCapability>();
        var result = await capability.RequestAsync(
            new ToolInteractionRequest { ToolName = "ask_user", Title = "Q" },
            timeout: null, CancellationToken.None);

        result.Outcome.Should().Be(ToolInteractionOutcome.Answered);
        parentCapability.LastRequest.Should().NotBeNull();
        parentCapability.LastRequest!.SourceLabel.Should().Be("researcher");
    }

    [Fact]
    public void DerivePassthrough_WithoutParentCapability_Throws()
    {
        var parent = GenerationContext.CreateEmpty();

        var act = () => GenerationContextFactory.DeriveForSubAgent(
            parent,
            new GenerationEnvironmentDescriptor(GenerationOrigin.SubAgent, Guid.NewGuid(), Guid.NewGuid(), DisplayName: "child"),
            CapabilityPolicy.Passthrough,
            "child");

        act.Should().Throw<CapabilityUnavailableException>()
            .Which.CapabilityType.Should().Be(typeof(IUserInteractionCapability));
    }

    private sealed class CustomCapabilityContributor : IEnvironmentCapabilityContributor
    {
        public bool Called { get; private set; }

        public void Contribute(EnvironmentCapabilityBuilder builder, GenerationEnvironmentDescriptor descriptor)
        {
            Called = true;
            builder.Add<CustomCapability>(new CustomCapability());
        }
    }

    [Fact]
    public void CreateForHost_UserOrigin_AddsUiInteraction()
    {
        var chat = new Chat { Name = "main" };
        var agent = Agent.Create("agent", "");
        var invocation = GenerationInvocation.ForUser(chat, agent);

        var context = GenerationContextFactory.CreateForHost(invocation, Mock.Of<IToolInteractionService>());

        context.Capabilities.Has<IUserInteractionCapability>().Should().BeTrue();
    }

    [Fact]
    public void CreateForHost_ProviderOrigin_HasNoInteractionByDefault()
    {
        var chat = new Chat { Name = "cron" };
        var agent = Agent.Create("agent", "");
        var invocation = GenerationInvocation.ForProvider(chat, agent, "evt", "Morning");

        var context = GenerationContextFactory.CreateForHost(invocation, Mock.Of<IToolInteractionService>());

        context.Capabilities.Has<IUserInteractionCapability>().Should().BeFalse();
        context.Descriptor.Origin.Should().Be(GenerationOrigin.Provider);
        context.Descriptor.DisplayName.Should().Be("Morning");
    }

    [Fact]
    public void CreateForHost_ProviderContributor_CanAddCustomCapability()
    {
        var chat = new Chat { Name = "cron" };
        var agent = Agent.Create("agent", "");
        var contributor = new CustomCapabilityContributor();
        var invocation = GenerationInvocation.ForProvider(chat, agent, "evt", "Morning", contributor);

        var context = GenerationContextFactory.CreateForHost(invocation, Mock.Of<IToolInteractionService>());

        contributor.Called.Should().BeTrue();
        context.Capabilities.Has<CustomCapability>().Should().BeTrue();
    }

    [Fact]
    public async Task DeriveConsume_ReturnsSuspended()
    {
        var parent = ContextWith(new RecordingInteractionCapability());
        var child = GenerationContextFactory.DeriveForSubAgent(
            parent,
            new GenerationEnvironmentDescriptor(GenerationOrigin.SubAgent, Guid.NewGuid(), Guid.NewGuid(), DisplayName: "child"),
            CapabilityPolicy.Consume,
            "child");

        var capability = child.Capabilities.Require<IUserInteractionCapability>();
        capability.Should().BeOfType<SuspendingInteractionCapability>();
        ((ISuspendableTool)new FakeSuspendableTool()).CanSuspend.Should().BeTrue();

        var result = await capability.RequestAsync(
            new ToolInteractionRequest { ToolName = "ask_user", Title = "Q" },
            timeout: null, CancellationToken.None);

        result.Outcome.Should().Be(ToolInteractionOutcome.Suspended);
    }

    private sealed class FakeSuspendableTool : ISuspendableTool
    {
        public bool CanSuspend => true;
    }
}
