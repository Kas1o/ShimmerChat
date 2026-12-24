using SharperLLM.Util;
using ShimmerChatBuiltin.Fragments;

namespace ShimmerChatBuiltin.Tests.Generation.Nodes;

public class FragmentNodeTests : NodeTestBase
{
    [Fact]
    public async Task Execute_AddsSegmentToFragments()
    {
        var node = new FragmentNode { Content = "Hello", From = PromptBuilder.From.user };
        var ctx = CreateContext();

        await node.ExecuteAsync(ctx);

        ctx.Env.Transient.Fragments.Should().HaveCount(1);
        ctx.Env.Transient.Fragments[0].Message.Content.Should().Be("Hello");
    }

    [Fact]
    public async Task Execute_SystemRole_CorrectFrom()
    {
        var node = new FragmentNode { Content = "System prompt", From = PromptBuilder.From.system };
        var ctx = CreateContext();

        await node.ExecuteAsync(ctx);

        ctx.Env.Transient.Fragments[0].From.Should().Be(PromptBuilder.From.system);
        ctx.Env.Transient.Fragments[0].SourceType.Should().Be(typeof(FragmentNode));
    }

    [Fact]
    public async Task Execute_UserRole_CorrectFrom()
    {
        var node = new FragmentNode { Content = "User message", From = PromptBuilder.From.user };
        var ctx = CreateContext();

        await node.ExecuteAsync(ctx);

        ctx.Env.Transient.Fragments[0].From.Should().Be(PromptBuilder.From.user);
    }

    [Fact]
    public async Task Execute_UseScribanOff_KeepsBracesLiteral()
    {
        var node = new FragmentNode { Content = "Hello {{ missing_value }}" };
        var ctx = CreateContext();

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.Transient.Fragments[0].Message.Content.Should().Be("Hello {{ missing_value }}");
    }

    [Fact]
    public async Task Execute_UseScribanOn_RendersTemplate()
    {
        var node = new FragmentNode
        {
            Content = "{{ for index in 1..3 }}{{ index * 2 }}{{ end }}",
            UseScriban = true
        };
        var ctx = CreateContext();

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.Transient.Fragments[0].Message.Content.Should().Be("246");
    }

    [Fact]
    public async Task Execute_UseScribanInvalid_FailsWithoutAddingFragment()
    {
        var node = new FragmentNode { Content = "{{ missing_value }}", UseScriban = true };
        var ctx = CreateContext();

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.TemplateRenderError);
        result.Details.Should().NotBeNullOrWhiteSpace();
        ctx.Env.Transient.Fragments.Should().BeEmpty();
    }
}
