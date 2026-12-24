using SharperLLM.Util;
using ShimmerChatBuiltin.Decision;

namespace ShimmerChatBuiltin.Tests.Decision;

public class DecisionInputResolverTests
{
    private static readonly DecisionInputResolver Resolver = new();

    [Fact]
    public async Task FullConversation_IncludesAllFragmentsAndRoleLabels()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.system, "system text"),
            (PromptBuilder.From.user, "first user"),
            (PromptBuilder.From.assistant, "assistant reply"),
            (PromptBuilder.From.user, "second user"));

        var result = await Resolver.ResolveAsync(
            new DecisionInputSource { Mode = DecisionInputSourceMode.FullConversation }, context);

        result.Success.Should().BeTrue();
        result.Input.Should().Be(
            "[system]\nsystem text\n\n[user]\nfirst user\n\n[assistant]\nassistant reply\n\n[user]\nsecond user");
    }

    [Fact]
    public async Task LastMessageOnly_NonUserLastMessage_IsExplicitFailure()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.user, "question"),
            (PromptBuilder.From.assistant, "answer"));

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.UserInput,
            UserInputLastMessageOnly = true
        }, context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DecisionInputLastMessageNotUser);
    }

    [Fact]
    public async Task LastMessageOnly_NoMessages_IsExplicitFailure()
    {
        var context = DecisionTestHarness.CreateContext();

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.UserInput,
            UserInputLastMessageOnly = true
        }, context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DecisionInputNoMessages);
    }

    [Fact]
    public async Task LastUserMessage_SkipsLaterNonUserFragments()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.user, "earlier user"),
            (PromptBuilder.From.user, "last user"),
            (PromptBuilder.From.assistant, "assistant"),
            (PromptBuilder.From.system, "system"));

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.UserInput,
            UserInputLastMessageOnly = false
        }, context);

        result.Success.Should().BeTrue();
        result.Input.Should().Be("last user");
    }

    [Fact]
    public async Task LastUserMessage_NoUserMessage_IsExplicitFailure()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.system, "system"),
            (PromptBuilder.From.assistant, "assistant"));

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.UserInput,
            UserInputLastMessageOnly = false
        }, context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DecisionInputNoUserMessage);
    }

    [Fact]
    public async Task CustomCode_ReturnsEvaluatedString()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.user, "hello"));

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.CustomCode,
            CustomCode = "\"prefix: \" + LastUserMessage"
        }, context);

        result.Success.Should().BeTrue();
        result.Input.Should().Be("prefix: hello");
    }

    [Fact]
    public async Task CustomCode_CompilationError_IsExplicitFailure()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.user, "hello"));

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.CustomCode,
            CustomCode = "this is not valid C#"
        }, context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DecisionInputCodeError);
        result.Details.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CustomCode_ExtraUsingsAndConversationTextAreAvailable()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.user, "abc123"));

        var result = await Resolver.ResolveAsync(new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.CustomCode,
            CustomUsings = "System.Text.RegularExpressions",
            CustomCode = "Regex.Replace(ConversationText, \"[0-9]+\", \"\")"
        }, context);

        result.Success.Should().BeTrue();
        result.Input.Should().Be("[user]\nabc");
    }

    [Fact]
    public async Task FullConversation_UseScriban_RendersCustomLayoutFromStructuredFragments()
    {
        var context = DecisionTestHarness.CreateContext(
            (PromptBuilder.From.system, "sys"),
            (PromptBuilder.From.user, "hello"));
        var source = new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.FullConversation,
            UseScriban = true,
            Template = "{{ pipeline }}|{{ user }}|{{ count }}|{{ for fragment in fragments }}{{ fragment.index }}:{{ fragment.role }}={{ fragment.content }};{{ end }}"
        };

        var result = await Resolver.ResolveAsync(source, context);

        result.Success.Should().BeTrue();
        result.Input.Should().Be("pre|User|2|0:system=sys;1:user=hello;");
    }

    [Fact]
    public async Task FullConversation_UseScribanInvalid_IsExplicitTemplateFailure()
    {
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "hello"));
        var source = new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.FullConversation,
            UseScriban = true,
            Template = "{{ missing_value }}"
        };

        var result = await Resolver.ResolveAsync(source, context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.TemplateRenderError);
        result.Details.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task FullConversation_UseScribanOff_IgnoresScribanTemplate()
    {
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "hello"));
        var source = new DecisionInputSource
        {
            Mode = DecisionInputSourceMode.FullConversation,
            UseScriban = false,
            Template = "{{ missing_value }}"
        };

        var result = await Resolver.ResolveAsync(source, context);

        result.Success.Should().BeTrue();
        result.Input.Should().Be("[user]\nhello");
    }
}
