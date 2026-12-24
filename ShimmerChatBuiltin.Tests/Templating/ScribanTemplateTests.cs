using Newtonsoft.Json;
using SharperLLM.Util;
using ShimmerChatBuiltin.Memory;
using ShimmerChatBuiltin.Misc.Node.PostGeneration;
using ShimmerChatBuiltin.Templating;
using ShimmerChatBuiltin.Tests.Generation.Nodes;
using ShimmerChatBuiltin.Variable;
using VariableModel = ShimmerChatBuiltin.Variable.Variable;

namespace ShimmerChatBuiltin.Tests.Templating;

public class ScribanPromptRendererTests
{
    private sealed class MutableTarget
    {
        public string Value { get; set; } = "before";
    }

    [Fact]
    public void Render_StrictVariables_UnknownNameIsExplicitFailure()
    {
        var result = ScribanPromptRenderer.Render("{{ missing_value }}", ScribanPromptRenderer.CreateModel());

        result.Success.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
        result.Details.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Render_SyntaxError_IsExplicitFailure()
    {
        var result = ScribanPromptRenderer.Render("{{ if value }}", ScribanPromptRenderer.CreateModel());

        result.Success.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Render_MemberAssignment_IsNotBlockedAtRuntime()
    {
        // IO 和对外赋值只做编辑器/文档警告，由可信模板作者自律，不在渲染器里拦截。
        var target = new MutableTarget();
        var model = ScribanPromptRenderer.CreateModel(("target", target));

        var result = ScribanPromptRenderer.Render(
            "{{ target.value = \"changed\" }}{{ target.value }}", model);

        result.Success.Should().BeTrue(result.Error);
        result.Text.Should().Be("changed");
        target.Value.Should().Be("changed");
    }
}

public class MemoryRetrieveTemplateTests
{
    private static readonly MemoryHit[] Hits =
    [
        new("m1", 0.9f, "alpha", "tag-a", DateTimeOffset.Parse("2025-01-02T03:04:05Z")),
        new("m2", 0.8f, "alpha", "tag-b", DateTimeOffset.Parse("2025-01-03T03:04:05Z")),
        new("m3", 0.7f, "beta", "tag-c", DateTimeOffset.Parse("2025-01-04T03:04:05Z"))
    ];

    [Fact]
    public void DefaultTemplate_MatchesLegacyWrapper()
    {
        var result = MemoryRetrieveNode.RenderMemories(
            Hits, "Profile", MemoryRetrieveNode.DefaultScribanTemplate);

        result.Success.Should().BeTrue(result.Error);
        result.Text.Should().Be("System Auto Recall Memories:\n{\nalpha\n---\nbeta\n}");
    }

    [Fact]
    public void CustomTemplate_ReceivesDeduplicatedMemoriesAndRawHitCount()
    {
        var result = MemoryRetrieveNode.RenderMemories(
            Hits,
            "Profile",
            "{{ memory_count }}:{{ profile }}|{{ for memory in memories }}{{ memory.id }}={{ memory.content }}({{ memory.tags }});{{ end }}|{{ memory_text }}");

        result.Success.Should().BeTrue(result.Error);
        result.Text.Should().Be("3:Profile|m1=alpha(tag-a);m3=beta(tag-c);|alpha\n---\nbeta");
    }

    [Fact]
    public void UnknownVariable_IsExplicitFailure()
    {
        var result = MemoryRetrieveNode.RenderMemories(Hits, "Profile", "{{ missing_value }}");

        result.Success.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }
}

public class VariableInjectTemplateTests : NodeTestBase
{
    private static string AgentVariablesJson()
    {
        var set = new VariableSet();
        set.SetVariable(VariableModel.Create("tone", VariableType.String, "calm"));
        set.SetVariable(VariableModel.Create("count", VariableType.Int, 3));
        return JsonConvert.SerializeObject(set);
    }

    [Fact]
    public async Task UseScribanOn_RendersStructuredVariables()
    {
        var context = CreateContext();
        KvMock.Setup(k => k.Read("AgentVariables", context.Env.Persistent.AgentGuid.ToString()))
            .Returns(AgentVariablesJson());
        var node = new VariableInjectNode
        {
            UseScriban = true,
            Template = "{{ variable_count }}|{{ for variable in variables }}{{ variable.name }}={{ variable.value }}({{ variable.type }});{{ end }}|{{ formatted_variables }}"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.Fragments.Should().ContainSingle();
        context.Env.Transient.Fragments[0].Message.Content
            .Should().Be("2|tone=calm(string);count=3(int);|tone: calm\ncount: 3");
    }

    [Fact]
    public async Task LegacyMode_StillUsesStringFormatTemplate()
    {
        var context = CreateContext();
        KvMock.Setup(k => k.Read("AgentVariables", context.Env.Persistent.AgentGuid.ToString()))
            .Returns(AgentVariablesJson());
        var node = new VariableInjectNode { template = "[vars: {0}]" };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.Fragments[0].Message.Content
            .Should().Be("[vars: tone: calm\ncount: 3]");
    }

    [Fact]
    public async Task UseScribanInvalid_FailsWithoutAddingFragment()
    {
        var context = CreateContext();
        var node = new VariableInjectNode { UseScriban = true, Template = "{{ missing_value }}" };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.TemplateRenderError);
        context.Env.Transient.Fragments.Should().BeEmpty();
    }
}

public class AutoChatNameTemplateTests
{
    private static readonly IReadOnlyList<(string Role, string Content)> Turns =
    [
        ("User", "hello"),
        ("Assistant", "hi there")
    ];

    [Fact]
    public void RenderPrompts_UsesSameModelForSystemAndUserTemplates()
    {
        var result = AutoChatNameNode.RenderPrompts(
            "MyChat",
            "[Current Title: MyChat]\n\nUser: hello\nAssistant: hi there",
            Turns,
            "SYS {{ current_title }} {{ message_count }}",
            "{{ for message in messages }}{{ message.role }}:{{ message.content }};{{ end }}");

        result.Success.Should().BeTrue(result.Error);
        result.SystemPrompt.Should().Be("SYS MyChat 2");
        result.UserPrompt.Should().Be("User:hello;Assistant:hi there;");
    }

    [Fact]
    public void DefaultTemplates_KeepLegacySystemPromptAndConversationPlaceholder()
    {
        var result = AutoChatNameNode.RenderPrompts(
            "MyChat",
            "CONVERSATION",
            Turns,
            AutoChatNameNode.DefaultSystemPrompt,
            AutoChatNameNode.DefaultScribanUserTemplate);

        result.Success.Should().BeTrue(result.Error);
        result.SystemPrompt.Should().Be("You are a concise title generator. Generate ONLY the title, no extra text.");
        result.UserPrompt.Should().Contain("Conversation:\nCONVERSATION\n\nTitle:");
    }

    [Fact]
    public void UnknownVariable_IsExplicitFailure()
    {
        var result = AutoChatNameNode.RenderPrompts(
            "MyChat", "CONVERSATION", Turns, "system", "{{ missing_value }}");

        result.Success.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
        result.UserPrompt.Should().BeNull();
    }
}

public class AutoChatNameScribanIntegrationTests : NodeTestBase
{
    private const string InitialName = "2025-1-1-00-00-00";

    private PostNodeExecutionContext CreatePostContext()
    {
        var configs = new List<ApiConfig>
        {
            new() { Id = Guid.NewGuid(), Name = "Pseudo", Type = ApiConfigType.Pseudo }
        };
        KvMock.Setup(k => k.Read("ApiSettings", "apiSetting"))
            .Returns(JsonConvert.SerializeObject(configs));

        TestChat.Name = InitialName;
        var persistent = CreatePersistentEnv();
        var preFragments = new[]
        {
            new ContextSegment
            {
                From = PromptBuilder.From.user,
                Message = new ChatMessage { Content = "hello" }
            }
        };
        var env = new PostGenerationEnv(
            new ChatMessage { Content = "world" },
            preFragments,
            persistent);
        return new PostNodeExecutionContext(env);
    }

    [Fact]
    public async Task Execute_UseScriban_RendersUserPromptAndAssignsGeneratedName()
    {
        var context = CreatePostContext();
        var node = new AutoChatNameNode
        {
            UseScriban = true,
            SystemTemplate = "SYS {{ current_title }}",
            Template = "TITLE[{{ current_title }}|{{ message_count }}|" +
                       "{{ for message in messages }}{{ message.role }}={{ message.content }};{{ end }}]"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        // Pseudo 客户端回显最后一条 user 消息，因此这里也验证了渲染结果实际进入请求。
        TestChat.Name.Should().Be($"TITLE[{InitialName}|2|User=hello;Assistant=world;]");
    }

    [Fact]
    public async Task Execute_UseScribanInvalid_FailsWithoutChangingChatName()
    {
        var context = CreatePostContext();
        var node = new AutoChatNameNode { UseScriban = true, Template = "{{ missing_value }}" };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.TemplateRenderError);
        result.Details.Should().NotBeNullOrWhiteSpace();
        TestChat.Name.Should().Be(InitialName);
    }
}
