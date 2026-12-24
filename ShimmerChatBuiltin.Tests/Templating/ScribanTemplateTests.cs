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

public class MemoryRetrieveTemplateTests : NodeTestBase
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

    [Fact]
    public void RenderMemories_WithExecutionContext_ExposesSharedVariables()
    {
        var context = CreateContext();
        context.Env.Transient.SharedState["route"] = "memory";

        var result = MemoryRetrieveNode.RenderMemories(
            Hits,
            "Profile",
            "{{ user }}|{{ char }}|{{ pipeline }}|{{ shared_state.route }}|{{ memories.size }}",
            context);

        result.Success.Should().BeTrue(result.Error);
        result.Text.Should().Be("User|TestAgent|pre|memory|2");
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
            Template = "{{ pipeline }}|{{ chat.name }}|{{ variable_count }}|{{ for variable in variables }}{{ variable.name }}={{ variable.value }}({{ variable.type }});{{ end }}|{{ formatted_variables }}"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.Fragments.Should().ContainSingle();
        context.Env.Transient.Fragments[0].Message.Content
            .Should().Be("pre|TestChat|2|tone=calm(string);count=3(int);|tone: calm\ncount: 3");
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

public class ScribanExecutionContextTests : NodeTestBase
{
    private static string VariablesJson(params (string Name, object Value)[] variables)
    {
        var set = new VariableSet();
        foreach (var (name, value) in variables)
        {
            var variable = value is int integer
                ? VariableModel.Create(name, VariableType.Int, integer)
                : VariableModel.Create(name, VariableType.String, value);
            set.SetVariable(variable);
        }
        return JsonConvert.SerializeObject(set);
    }

    [Fact]
    public async Task FragmentTemplate_ExposesCuratedAndRawPreExecutionContext()
    {
        var context = CreateContext();
        context.Env.Persistent.Agent.Name = "Nova";
        context.Env.Persistent.Chat.Name = "测试会话";
        context.Env.Transient.SharedState["route"] = "research";
        KvMock.Setup(k => k.Read("User", "username")).Returns("Alice");
        KvMock.Setup(k => k.Read("AgentVariables", context.Env.Persistent.AgentGuid.ToString()))
            .Returns(VariablesJson(("tone", "calm"), ("count", 3)));
        KvMock.Setup(k => k.Read("ChatVariables", context.Env.Persistent.ChatGuid.ToString()))
            .Returns(VariablesJson(("tone", "formal")));
        TestChat.AddMessage(new Message
        {
            sender = Sender.User,
            timestamp = DateTime.UtcNow,
            Content = "hello"
        });
        var node = new FragmentNode
        {
            UseScriban = true,
            Content =
                "{{ user }}|{{ char }}|{{ chat.name }}|{{ agent.name }}|{{ chat_name }}|{{ pipeline }}|" +
                "{{ runtime_variables.tone }}/{{ runtime_variables.count }}/{{ runtime_variables[\"tone\"] }}|" +
                "{{ agent_variables.tone }}/{{ chat_variables.tone }}|" +
                "{{ shared_state.route }}|{{ context_fragments.size }}|{{ pre_fragments.size }}|" +
                "{{ chat_messages.size }}|{{ all_messages.size }}|" +
                "{{ context.env.persistent.chat.name }}|{{ env.transient.shared_state.route }}"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue(result.Details);
        context.Env.Transient.Fragments[0].Message.Content.Should().Be(
            "Alice|Nova|测试会话|Nova|测试会话|pre|formal/3/formal|calm/formal|research|0|0|1|1|测试会话|research");
    }

    [Fact]
    public async Task FragmentTemplate_ExposesRawObjectsInsideContextAndChatSnapshots()
    {
        var context = CreateContext();
        context.Env.Transient.Fragments.Add(new ContextSegment
        {
            From = PromptBuilder.From.system,
            Message = new ChatMessage { Content = "seed" }
        });
        TestChat.AddMessage(new Message
        {
            sender = Sender.User,
            timestamp = DateTime.UtcNow,
            Content = "hello"
        });
        var node = new FragmentNode
        {
            UseScriban = true,
            Content = "{{ context_fragments.size }}|{{ context_fragments[0].from }}|{{ context_fragments[0].message.content }}|" +
                      "{{ chat_messages.size }}|{{ chat_messages[0].sender }}|{{ chat_messages[0].content }}"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue(result.Details);
        context.Env.Transient.Fragments[^1].Message.Content.Should().Be("1|system|seed|1|user|hello");
    }

    [Fact]
    public async Task FragmentTemplate_CanMutateRawSharedStateAndChatReferences()
    {
        var context = CreateContext();
        context.Env.Transient.SharedState["route"] = "old";
        var node = new FragmentNode
        {
            UseScriban = true,
            Content = "{{ shared_state[\"route\"] = \"new\" }}{{ chat.name = \"Renamed\" }}{{ shared_state.route }}"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue(result.Details);
        context.Env.Transient.SharedState["route"].Should().Be("new");
        TestChat.Name.Should().Be("Renamed");
        context.Env.Transient.Fragments[0].Message.Content.Should().Be("new");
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
        KvMock.Setup(k => k.Read("User", "username")).Returns("Alice");
        var agentVariables = new VariableSet();
        agentVariables.SetVariable(VariableModel.Create("tone", VariableType.String, "calm"));
        KvMock.Setup(k => k.Read("AgentVariables", persistent.AgentGuid.ToString()))
            .Returns(JsonConvert.SerializeObject(agentVariables));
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
        context.Env.SharedState["route"] = "post";
        var node = new AutoChatNameNode
        {
            UseScriban = true,
            SystemTemplate = "SYS {{ user }} {{ pipeline }} {{ response_text }}",
            Template = "{{ pipeline }}|{{ user }}|{{ char }}|{{ chat.name }}|{{ response_text }}|" +
                       "{{ env.response_text }}|{{ env.response_message.content }}|{{ round_index }}|" +
                       "{{ shared_state.route }}|{{ runtime_variables.tone }}|TITLE[{{ current_title }}|{{ message_count }}|" +
                       "{{ for message in messages }}{{ message.role }}={{ message.content }};{{ end }}]"
        };

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        // Pseudo 客户端回显最后一条 user 消息，因此这里也验证了渲染结果实际进入请求。
        TestChat.Name.Should().Be(
            $"post|Alice|TestAgent|{InitialName}|world|world|world|0|post|calm|" +
            $"TITLE[{InitialName}|2|User=hello;Assistant=world;]");
    }

    [Fact]
    public void RenderPrompts_WithPostExecutionContext_InjectsSharedValuesIntoBothPrompts()
    {
        var context = CreatePostContext();
        context.Env.SharedState["route"] = "post";

        var rendered = AutoChatNameNode.RenderPrompts(
            InitialName,
            "CONVO",
            [("User", "hello")],
            "SYS {{ pipeline }} {{ user }} {{ response_text }} {{ round_index }} {{ shared_state.route }}",
            "USER {{ chat_name }} {{ runtime_variables.tone }}",
            context);

        rendered.Success.Should().BeTrue(rendered.Error);
        rendered.SystemPrompt.Should().Be("SYS post Alice world 0 post");
        rendered.UserPrompt.Should().Be($"USER {InitialName} calm");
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
