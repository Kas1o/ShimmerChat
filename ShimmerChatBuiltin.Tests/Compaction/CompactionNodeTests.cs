using System.Runtime.CompilerServices;
using SharperLLM.API;
using SharperLLM.FunctionCalling;
using SharperLLM.Util;
using ShimmerChatBuiltin.Compaction;
using ShimmerChatBuiltin.Misc.Node.PreGeneration;
using ShimmerChatLib.Compaction;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Compaction;

internal sealed class CompactionTestLoc : ILocService
{
    public string CurrentCulture => "en-US";
    public IReadOnlyList<string> SupportedCultures => ["en-US"];
    public string this[string key] => key;
    public string Format(string key, params object[] args) => key;
    public string Format(string key, params (string name, object value)[] args) => key;
    public void SetCulture(string culture) { }
}

internal sealed class FakeCompactChatClient : IChatCompletionClient
{
    public List<PromptBuilder> Requests { get; } = [];
    public string ResponseContent { get; set; } = "SUMMARY";
    public Exception? Error { get; set; }

    public Task<ResponseEx> GenerateAsync(PromptBuilder pb)
    {
        Requests.Add(pb);
        if (Error != null)
            throw Error;

        return Task.FromResult(new ResponseEx
        {
            Body = new ChatMessage { Content = ResponseContent },
            FinishReason = FinishReason.Stop
        });
    }

    public async IAsyncEnumerable<ResponseEx> GenerateStreamAsync(
        PromptBuilder pb,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }
}

public abstract class CompactionTestBase
{
    protected readonly Mock<IKVDataService> KvMock = new();
    protected readonly Mock<IToolRegistry> ToolRegistryMock = new();
    protected readonly Mock<IPreGenerationNodeSerializer> SerializerMock = new();
    protected readonly Mock<IDebugOutputService> DebugOutputMock = new();
    protected readonly Mock<IMessageStoreService> StoreMock = new();
    protected readonly Mock<IImageAttachmentService> ImageAttachmentsMock = new();

    protected CompactionTestBase()
    {
        ImageAttachmentsMock
            .Setup(s => s.ToChatImageAsync(It.IsAny<MessageImage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MessageImage image, CancellationToken _) =>
                ChatImage.FromBase64(image.Base64 ?? "resolved", image.MimeType));
        ImageAttachmentsMock
            .Setup(s => s.ToChatImageAsync(
                It.IsAny<MessageImage>(), It.IsAny<ImageProcessingOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MessageImage image, ImageProcessingOptions? _, CancellationToken _) =>
                ChatImage.FromBase64(image.Base64 ?? "resolved", image.MimeType));
    }

    protected static Message Msg(string sender, string content) => new()
    {
        sender = sender,
        timestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Content = content
    };

    protected static Chat ChatWith(params Message[] messages)
    {
        var chat = new Chat { Name = "TestChat" };
        foreach (var message in messages)
            chat.AddMessage(message);
        return chat;
    }

    protected static Message CreateAnchor(Chat chat, int prefixCount, string text,
        string source = CompactSources.PreGenerationAuto)
    {
        var prefix = chat.Messages.Take(prefixCount).ToList();
        var anchor = Msg(Sender.System, text);
        CompactMetadata.Write(anchor, new CompactData
        {
            Text = text,
            Source = source,
            Hash = CompactHash.Compute(prefix),
            CompressedCount = prefix.Count,
            CompressedThroughMessageId = prefix.Count > 0 ? prefix[^1].Id.ToString() : null,
            CreatedAtUtc = DateTime.UtcNow
        });
        return anchor;
    }

    protected static void InsertMessage(Chat chat, int index, Message message)
    {
        chat.InsertMessageAtActiveIndex(index, message);
    }

    protected PersistentEnv NewPersistent(Chat chat, bool withStore = false) => new()
    {
        KVData = KvMock.Object,
        ToolRegistry = ToolRegistryMock.Object,
        Serializer = SerializerMock.Object,
        LocService = new CompactionTestLoc(),
        DebugOutput = DebugOutputMock.Object,
        ImageAttachments = ImageAttachmentsMock.Object,
        Chat = chat,
        Agent = Agent.Create("TestAgent", ""),
        MessageStore = withStore ? StoreMock.Object : null
    };

    protected PreNodeExecutionContext Pre(Chat chat, IChatCompletionClient? client = null, bool withStore = false)
    {
        var env = new PreGenerationEnv(NewPersistent(chat, withStore));
        if (client != null)
        {
            env.Transient.API = new APISetting
            {
                ChatClient = client,
                SupportsStreaming = false,
                SupportsToolCalling = false
            };
        }

        return new PreNodeExecutionContext(env);
    }

    protected PostNodeExecutionContext Post(
        Chat chat,
        Message? current,
        ChatMessage response,
        bool withStore = false)
    {
        var env = new PostGenerationEnv(
            response,
            Array.Empty<ContextSegment>(),
            NewPersistent(chat, withStore),
            currentMessage: current);
        return new PostNodeExecutionContext(env);
    }
}

public class AutoCompactNodeTests : CompactionTestBase
{
    [Fact]
    public async Task NoApi_FailsWithApiUnavailable()
    {
        var chat = ChatWith(
            Msg(Sender.User, "a"),
            Msg(Sender.AI, "b"),
            Msg(Sender.User, "c"));
        var node = new AutoCompactNode { MinMessages = 1, MinChars = int.MaxValue, KeepRecentMessages = 0 };
        var context = Pre(chat);

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ApiUnavailable);
        chat.Messages.Should().HaveCount(3);
    }

    [Fact]
    public async Task BelowThreshold_DoesNotCallApiOrChangeChat()
    {
        var client = new FakeCompactChatClient();
        var chat = ChatWith(
            Msg(Sender.User, "a"),
            Msg(Sender.AI, "b"),
            Msg(Sender.User, "c"));
        var node = new AutoCompactNode { MinMessages = 10, MinChars = int.MaxValue, KeepRecentMessages = 1 };
        var context = Pre(chat, client);

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        client.Requests.Should().BeEmpty();
        chat.Messages.Should().HaveCount(3);
    }

    [Fact]
    public async Task CompactsOldMessages_InsertsPersistentAnchorBeforeKeptRecent()
    {
        var client = new FakeCompactChatClient { ResponseContent = "  HANDOFF  " };
        var chat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"),
            Msg(Sender.User, "old-2"),
            Msg(Sender.AI, "old-3"),
            Msg(Sender.User, "kept-0"),
            Msg(Sender.AI, "kept-1"));
        var originalPrefix = chat.Messages.Take(4).ToList();
        var node = new AutoCompactNode
        {
            MinMessages = 3,
            MinChars = int.MaxValue,
            KeepRecentMessages = 2
        };
        var context = Pre(chat, client, withStore: true);

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        client.Requests.Should().ContainSingle();
        client.Requests[0].Messages.Single().Item1.Content.Should()
            .Contain("old-0").And.Contain("old-3").And.NotContain("kept-0");

        chat.Messages.Should().HaveCount(7);
        chat.ValidateTree().Should().BeNull();
        var anchor = chat.Messages[4];
        anchor.sender.Should().Be(Sender.System);
        anchor.Content.Should().Be("HANDOFF");
        CompactMetadata.TryRead(anchor, out var data, out var error).Should().BeTrue(error);
        data!.Source.Should().Be(CompactSources.PreGenerationAuto);
        data.Text.Should().Be("HANDOFF");
        data.Hash.Should().Be(CompactHash.Compute(originalPrefix));
        data.CompressedCount.Should().Be(4);
        data.CompressedThroughMessageId.Should().Be(originalPrefix[^1].Id.ToString());
        chat.Messages[5].Content.Should().Be("kept-0");
        chat.Messages[6].Content.Should().Be("kept-1");

        StoreMock.Verify(s => s.DeleteAllMessages(chat.Guid), Times.Once);
        StoreMock.Verify(s => s.InsertMessage(chat.Guid, It.IsAny<Message>()), Times.Exactly(7));
    }

    [Fact]
    public async Task ExistingHashMismatch_FailsByDefault()
    {
        var client = new FakeCompactChatClient();
        var chat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"));
        var anchor = CreateAnchor(chat, 2, "old summary");
        CompactMetadata.TryRead(anchor, out var data, out _);
        data!.Hash = "bad-hash";
        CompactMetadata.Write(anchor, data);
        chat.AddMessage(anchor);
        chat.AddMessage(Msg(Sender.User, "new-0"));
        chat.AddMessage(Msg(Sender.AI, "new-1"));
        var node = new AutoCompactNode
        {
            MinMessages = 1,
            MinChars = int.MaxValue,
            KeepRecentMessages = 0,
            VerifyHash = true
        };

        var result = await node.ExecuteAsync(Pre(chat, client));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CompactHashMismatch);
        client.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExistingHashMismatch_CanBeIgnored()
    {
        var client = new FakeCompactChatClient();
        var chat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"));
        var anchor = CreateAnchor(chat, 2, "old summary");
        CompactMetadata.TryRead(anchor, out var data, out _);
        data!.Hash = "bad-hash";
        CompactMetadata.Write(anchor, data);
        chat.AddMessage(anchor);
        chat.AddMessage(Msg(Sender.User, "new-0"));
        var node = new AutoCompactNode
        {
            MinMessages = 1,
            MinChars = int.MaxValue,
            KeepRecentMessages = 0,
            VerifyHash = false
        };

        var result = await node.ExecuteAsync(Pre(chat, client));

        result.Success.Should().BeTrue();
        client.Requests.Should().ContainSingle();
        client.Requests[0].Messages.Single().Item1.Content.Should().Contain("old summary");
    }

    [Fact]
    public async Task EmptySummary_FailsWithParseError()
    {
        var client = new FakeCompactChatClient { ResponseContent = "   " };
        var chat = ChatWith(
            Msg(Sender.User, "a"),
            Msg(Sender.AI, "b"),
            Msg(Sender.User, "c"));
        var node = new AutoCompactNode { MinMessages = 1, MinChars = int.MaxValue, KeepRecentMessages = 1 };

        var result = await node.ExecuteAsync(Pre(chat, client));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParseError);
        chat.Messages.Should().HaveCount(3);
    }

    [Fact]
    public async Task ApiException_FailsWithServiceError()
    {
        var client = new FakeCompactChatClient { Error = new InvalidOperationException("boom") };
        var chat = ChatWith(
            Msg(Sender.User, "a"),
            Msg(Sender.AI, "b"),
            Msg(Sender.User, "c"));
        var node = new AutoCompactNode { MinMessages = 1, MinChars = int.MaxValue, KeepRecentMessages = 1 };

        var result = await node.ExecuteAsync(Pre(chat, client));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ServiceError);
        result.Details.Should().Contain("boom");
    }

    [Fact]
    public async Task Boundary_DoesNotSplitToolCallFromItsResults()
    {
        var assistant = Msg(Sender.AI, "");
        assistant.ToolCalls =
        [
            new ToolCall { id = "c1", name = "search", arguments = "{}" }
        ];
        var toolResult = Msg(Sender.ToolResult, "result");
        toolResult.ApiMessageId = "c1";
        var chat = ChatWith(
            Msg(Sender.User, "go"),
            assistant,
            toolResult,
            Msg(Sender.User, "after"));
        var node = new AutoCompactNode
        {
            MinMessages = 1,
            MinChars = int.MaxValue,
            KeepRecentMessages = 2
        };

        var result = await node.ExecuteAsync(Pre(chat, new FakeCompactChatClient()));

        result.Success.Should().BeTrue();
        chat.Messages[1].Metadata.Should().ContainKey(CompactMetadata.MetadataKey);
        chat.Messages[2].sender.Should().Be(Sender.AI);
        chat.Messages[3].sender.Should().Be(Sender.ToolResult);
    }

    [Fact]
    public async Task UseScriban_RendersStructuredMessagesIntoPrompt()
    {
        var client = new FakeCompactChatClient();
        var chat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"),
            Msg(Sender.User, "old-2"),
            Msg(Sender.User, "kept"));
        var node = new AutoCompactNode
        {
            MinMessages = 3,
            MinChars = int.MaxValue,
            KeepRecentMessages = 1,
            UseScriban = true,
            Template = "{{ pipeline }}|{{ chat_name }}|COUNT={{ message_count }}|" +
                       "{{ for message in messages }}{{ message.role }}:{{ message.content }};{{ end }}"
        };

        var result = await node.ExecuteAsync(Pre(chat, client));

        result.Success.Should().BeTrue();
        client.Requests.Should().ContainSingle();
        client.Requests[0].Messages.Single().Item1.Content
            .Should().Be("pre|TestChat|COUNT=3|User:old-0;Assistant:old-1;User:old-2;");
        chat.Messages.Should().Contain(message => message.Content == "SUMMARY");
    }

    [Fact]
    public async Task UseScribanInvalid_FailsBeforeCallingApiOrChangingChat()
    {
        var client = new FakeCompactChatClient();
        var chat = ChatWith(Msg(Sender.User, "old-0"), Msg(Sender.AI, "old-1"), Msg(Sender.User, "kept"));
        var before = chat.Messages.Select(message => message.Id).ToList();
        var node = new AutoCompactNode
        {
            MinMessages = 2,
            MinChars = int.MaxValue,
            KeepRecentMessages = 1,
            UseScriban = true,
            Template = "{{ missing_value }}"
        };

        var result = await node.ExecuteAsync(Pre(chat, client));

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.TemplateRenderError);
        result.Details.Should().NotBeNullOrWhiteSpace();
        client.Requests.Should().BeEmpty();
        chat.Messages.Select(message => message.Id).Should().Equal(before);
    }

    [Fact]
    public async Task UseScriban_DefaultTemplateProducesSamePromptAsLegacy()
    {
        var legacyClient = new FakeCompactChatClient();
        var legacyChat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"),
            Msg(Sender.User, "old-2"),
            Msg(Sender.User, "kept"));
        var legacyNode = new AutoCompactNode
        {
            MinMessages = 3,
            MinChars = int.MaxValue,
            KeepRecentMessages = 1
        };
        (await legacyNode.ExecuteAsync(Pre(legacyChat, legacyClient))).Success.Should().BeTrue();

        var templateClient = new FakeCompactChatClient();
        var templateChat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"),
            Msg(Sender.User, "old-2"),
            Msg(Sender.User, "kept"));
        var templateNode = new AutoCompactNode
        {
            MinMessages = 3,
            MinChars = int.MaxValue,
            KeepRecentMessages = 1,
            UseScriban = true
        };
        var result = await templateNode.ExecuteAsync(Pre(templateChat, templateClient));

        result.Success.Should().BeTrue();
        templateClient.Requests.Should().ContainSingle();
        templateClient.Requests[0].Messages.Single().Item1.Content.Should().Be(
            legacyClient.Requests[0].Messages.Single().Item1.Content);
    }
}

public class RequestCompactNodeTests : CompactionTestBase
{
    [Fact]
    public async Task NoPendingRequest_AppendsPromptWithSelectedRoleAndContinues()
    {
        var chat = ChatWith(Msg(Sender.AI, "previous"));
        var current = chat.Messages[0];
        var node = new RequestCompactNode
        {
            Role = CompactRequestRole.System,
            Prompt = "Please compact."
        };
        var context = Post(chat, current, new ChatMessage { Content = "previous" });

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.LoopDirective.Should().Be(PostLoopDirective.Continue);
        context.Env.ChatMutated.Should().BeTrue();
        chat.Messages.Should().HaveCount(2);
        var prompt = chat.Messages[1];
        prompt.sender.Should().Be(Sender.System);
        prompt.Content.Should().Be("Please compact.");
        prompt.Metadata.Should().ContainKey(CompactMetadata.RequestMetadataKey);
    }

    [Fact]
    public async Task PendingRequest_CapturesResponseMetadataAndRemovesPrompt()
    {
        var prefix0 = Msg(Sender.User, "one");
        var prefix1 = Msg(Sender.AI, "two");
        var request = Msg(Sender.User, "compact please");
        request.Metadata[CompactMetadata.RequestMetadataKey] = true;
        var current = Msg(Sender.AI, "HANDOFF");
        var chat = ChatWith(prefix0, prefix1, request, current);
        var response = new ChatMessage { Content = "  HANDOFF  " };
        var node = new RequestCompactNode();
        var context = Post(chat, current, response);

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.LoopDirective.Should().Be(PostLoopDirective.Stop);
        context.Env.ChatMutated.Should().BeTrue();
        chat.Messages.Should().Equal(prefix0, prefix1, current);
        chat.ValidateTree().Should().BeNull();

        CompactMetadata.TryRead(current, out var data, out var error).Should().BeTrue(error);
        data!.Text.Should().Be("HANDOFF");
        data.Source.Should().Be(CompactSources.PostGenerationRequest);
        data.Hash.Should().Be(CompactHash.Compute(new[] { prefix0, prefix1 }));
        data.CompressedCount.Should().Be(2);
        data.CompressedThroughMessageId.Should().Be(prefix1.Id.ToString());
    }

    [Fact]
    public async Task KeepPromptMessage_RemovesMarkerButHashesIncludingPrompt()
    {
        var prefix = Msg(Sender.User, "one");
        var request = Msg(Sender.User, "compact please");
        request.Metadata[CompactMetadata.RequestMetadataKey] = true;
        var current = Msg(Sender.AI, "HANDOFF");
        var chat = ChatWith(prefix, request, current);
        var node = new RequestCompactNode { RemovePromptMessage = false };
        var context = Post(chat, current, new ChatMessage { Content = "HANDOFF" });

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        chat.Messages.Should().Equal(prefix, request, current);
        request.Metadata.Should().NotContainKey(CompactMetadata.RequestMetadataKey);
        CompactMetadata.TryRead(current, out var data, out var error).Should().BeTrue(error);
        data!.Hash.Should().Be(CompactHash.Compute(new[] { prefix, request }));
        data.CompressedCount.Should().Be(2);
    }

    [Fact]
    public async Task EmptyResponse_FailsWithoutWritingMetadata()
    {
        var request = Msg(Sender.User, "compact please");
        request.Metadata[CompactMetadata.RequestMetadataKey] = true;
        var current = Msg(Sender.AI, "");
        var chat = ChatWith(request, current);
        var context = Post(chat, current, new ChatMessage { Content = "   " });

        var result = await new RequestCompactNode().ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParseError);
        current.Metadata.Should().NotContainKey(CompactMetadata.MetadataKey);
        request.Metadata.Should().ContainKey(CompactMetadata.RequestMetadataKey);
    }

    [Fact]
    public async Task ToolCallResponse_DefersCaptureAndKeepsPendingRequest()
    {
        var request = Msg(Sender.User, "compact please");
        request.Metadata[CompactMetadata.RequestMetadataKey] = true;
        var current = Msg(Sender.AI, "");
        var chat = ChatWith(request, current);
        var response = new ChatMessage
        {
            Content = "text",
            toolCalls = [new ToolCall { id = "c1", name = "search" }]
        };
        var context = Post(chat, current, response);

        var result = await new RequestCompactNode().ExecuteAsync(context);

        result.Success.Should().BeTrue();
        current.Metadata.Should().NotContainKey(CompactMetadata.MetadataKey);
        request.Metadata.Should().ContainKey(CompactMetadata.RequestMetadataKey);
    }

    [Fact]
    public async Task ToolCallRound_DoesNotAppendPrompt()
    {
        var chat = ChatWith(Msg(Sender.AI, ""));
        var current = chat.Messages[0];
        var response = new ChatMessage
        {
            Content = "",
            toolCalls = [new ToolCall { id = "c1", name = "search" }]
        };
        var context = Post(chat, current, response);

        var result = await new RequestCompactNode().ExecuteAsync(context);

        result.Success.Should().BeTrue();
        chat.Messages.Should().ContainSingle();
        context.Env.LoopDirective.Should().Be(PostLoopDirective.Stop);
    }

    [Fact]
    public async Task PendingRequestAfterResponse_FailsExplicitly()
    {
        var current = Msg(Sender.AI, "HANDOFF");
        var request = Msg(Sender.User, "compact please");
        request.Metadata[CompactMetadata.RequestMetadataKey] = true;
        var chat = ChatWith(current, request);
        var context = Post(chat, current, new ChatMessage { Content = "HANDOFF" });

        var result = await new RequestCompactNode().ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DataMissing);
        current.Metadata.Should().NotContainKey(CompactMetadata.MetadataKey);
    }
}

public class ApplyCompactNodeTests : CompactionTestBase
{
    [Fact]
    public async Task AutoCompact_ThenAppend_ThenApply_EndToEnd()
    {
        var client = new FakeCompactChatClient { ResponseContent = "HANDOFF" };
        var chat = ChatWith(
            Msg(Sender.User, "old-0"),
            Msg(Sender.AI, "old-1"),
            Msg(Sender.User, "old-2"),
            Msg(Sender.User, "latest"));
        var auto = new AutoCompactNode
        {
            MinMessages = 2,
            MinChars = int.MaxValue,
            KeepRecentMessages = 1
        };
        var context = Pre(chat, client);

        (await auto.ExecuteAsync(context)).Success.Should().BeTrue();
        (await new AppendChatMessagesNode().ExecuteAsync(context)).Success.Should().BeTrue();
        (await new ApplyCompactNode().ExecuteAsync(context)).Success.Should().BeTrue();

        context.Env.Transient.Fragments.Should().HaveCount(2);
        context.Env.Transient.Fragments[0].Message.Content.Should().Be("HANDOFF");
        context.Env.Transient.Fragments[1].Message.Content.Should().Be("latest");
    }

    [Fact]
    public async Task RequestCompact_ThenAppend_ThenApply_EndToEnd()
    {
        var chat = ChatWith(Msg(Sender.User, "old-0"), Msg(Sender.AI, "old-1"));
        var requestNode = new RequestCompactNode { Prompt = "Please compact." };
        var firstRound = Post(chat, chat.Messages[^1], new ChatMessage { Content = "old-1" });
        (await requestNode.ExecuteAsync(firstRound)).Success.Should().BeTrue();

        var handoff = Msg(Sender.AI, "HANDOFF");
        chat.AddMessage(handoff);
        var secondRound = Post(chat, handoff, new ChatMessage { Content = "HANDOFF" });
        (await requestNode.ExecuteAsync(secondRound)).Success.Should().BeTrue();

        var pre = Pre(chat);
        (await new AppendChatMessagesNode().ExecuteAsync(pre)).Success.Should().BeTrue();
        (await new ApplyCompactNode().ExecuteAsync(pre)).Success.Should().BeTrue();
        pre.Env.Transient.Fragments.Should().ContainSingle()
            .Which.Message.Content.Should().Be("HANDOFF");
    }

    [Fact]
    public async Task AppliesCompact_ReplacesPrefixAndAnchor_KeepsTailAndNonChatFragments()
    {
        var prefix0 = Msg(Sender.User, "one");
        var prefix1 = Msg(Sender.AI, "two");
        var tail = Msg(Sender.User, "latest");
        var chat = ChatWith(prefix0, prefix1);
        var anchor = CreateAnchor(chat, 2, "HANDOFF");
        chat.AddMessage(anchor);
        chat.AddMessage(tail);

        var context = Pre(chat);
        context.Env.Transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = "system prompt" },
            From = PromptBuilder.From.system
        });
        var append = await new AppendChatMessagesNode().ExecuteAsync(context);
        append.Success.Should().BeTrue();
        context.Env.Transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = "memory" },
            From = PromptBuilder.From.system
        });

        var result = await new ApplyCompactNode().ExecuteAsync(context);

        result.Success.Should().BeTrue();
        var fragments = context.Env.Transient.Fragments;
        fragments.Should().HaveCount(4);
        fragments[0].Message.Content.Should().Be("system prompt");
        fragments[1].Message.Content.Should().Be("HANDOFF");
        fragments[1].From.Should().Be(PromptBuilder.From.system);
        fragments[1].SourceType.Should().Be(typeof(ApplyCompactNode));
        fragments[1].Metadata[ApplyCompactNode.CompactAppliedKey].Should().Be(true);
        fragments[1].Metadata[ApplyCompactNode.CompactSourceKey].Should().Be(CompactSources.PreGenerationAuto);
        fragments[1].Metadata[ApplyCompactNode.CompressedCountKey].Should().Be(2);
        fragments[1].Metadata[ApplyCompactNode.CompactAnchorMessageIdKey].Should().Be(anchor.Id.ToString());
        fragments[2].Message.Content.Should().Be("latest");
        fragments[3].Message.Content.Should().Be("memory");
    }

    [Fact]
    public async Task NoCompact_IsNoOp()
    {
        var chat = ChatWith(Msg(Sender.User, "one"), Msg(Sender.AI, "two"));
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);
        var before = context.Env.Transient.Fragments.Select(f => f.Message.Content).ToList();

        var result = await new ApplyCompactNode().ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.Fragments.Select(f => f.Message.Content).Should().Equal(before);
    }

    [Fact]
    public async Task HashMismatch_FailsByDefaultAndLeavesFragmentsUnchanged()
    {
        var prefix0 = Msg(Sender.User, "one");
        var prefix1 = Msg(Sender.AI, "two");
        var chat = ChatWith(prefix0, prefix1);
        var anchor = CreateAnchor(chat, 2, "HANDOFF");
        chat.AddMessage(anchor);
        prefix0.Content = "edited";
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);
        var before = context.Env.Transient.Fragments.Count;

        var result = await new ApplyCompactNode().ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CompactHashMismatch);
        context.Env.Transient.Fragments.Should().HaveCount(before);
    }

    [Fact]
    public async Task HashMismatch_CanBeIgnored()
    {
        var prefix0 = Msg(Sender.User, "one");
        var prefix1 = Msg(Sender.AI, "two");
        var chat = ChatWith(prefix0, prefix1);
        var anchor = CreateAnchor(chat, 2, "HANDOFF");
        chat.AddMessage(anchor);
        prefix0.Content = "edited";
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);

        var result = await new ApplyCompactNode { VerifyHash = false }.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.Fragments.Should().ContainSingle()
            .Which.Message.Content.Should().Be("HANDOFF");
    }

    [Fact]
    public async Task CorruptCompactMetadata_FailsWithParseError()
    {
        var chat = ChatWith(Msg(Sender.User, "one"));
        var anchor = Msg(Sender.System, "HANDOFF");
        anchor.Metadata[CompactMetadata.MetadataKey] = "{broken";
        chat.AddMessage(anchor);
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);

        var result = await new ApplyCompactNode().ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParseError);
    }

    [Fact]
    public async Task NoAppendFragments_FailsInsteadOfSilentlySendingFullHistory()
    {
        var chat = ChatWith(Msg(Sender.User, "one"));
        chat.AddMessage(CreateAnchor(chat, 1, "HANDOFF"));
        var context = Pre(chat);

        var result = await new ApplyCompactNode().ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DataMissing);
    }

    [Fact]
    public async Task ToolResultRole_IsRejected()
    {
        var chat = ChatWith(Msg(Sender.User, "one"));
        var context = Pre(chat);

        var result = await new ApplyCompactNode { CompactRole = PromptBuilder.From.tool_result }
            .ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
    }

    [Fact]
    public async Task CompressedToolCallPlaceholder_IsRemovedWithItsAssistant()
    {
        var assistant = Msg(Sender.AI, "");
        assistant.ToolCalls =
        [
            new ToolCall { id = "c1", name = "search", arguments = "{}" }
        ];
        var tail = Msg(Sender.User, "latest");
        var chat = ChatWith(assistant);
        var anchor = CreateAnchor(chat, 1, "HANDOFF");
        chat.AddMessage(anchor);
        chat.AddMessage(tail);
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);
        context.Env.Transient.Fragments.Should().HaveCount(4); // assistant, placeholder, anchor, tail

        var result = await new ApplyCompactNode().ExecuteAsync(context);

        result.Success.Should().BeTrue();
        context.Env.Transient.Fragments.Select(f => f.Message.Content)
            .Should().Equal("HANDOFF", "latest");
    }

    [Fact]
    public async Task UseScriban_WrapsSummaryWithCompactVariablesAndKeepsMetadata()
    {
        var chat = ChatWith(Msg(Sender.User, "one"), Msg(Sender.AI, "two"));
        var anchor = CreateAnchor(chat, 2, "HANDOFF");
        chat.AddMessage(anchor);
        chat.AddMessage(Msg(Sender.User, "latest"));
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);

        var node = new ApplyCompactNode
        {
            UseScriban = true,
            Template = "{{ user }}@{{ pipeline }}:SUMMARY[{{ compressed_count }}|{{ source }}|{{ anchor_message_id }}]\n{{ summary }}"
        };
        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        var compact = context.Env.Transient.Fragments.Single(fragment =>
            fragment.Metadata.ContainsKey(ApplyCompactNode.CompactAppliedKey));
        compact.Message.Content.Should().Be(
            $"User@pre:SUMMARY[2|{CompactSources.PreGenerationAuto}|{anchor.Id}]\nHANDOFF");
        compact.Metadata[ApplyCompactNode.CompactSourceKey].Should().Be(CompactSources.PreGenerationAuto);
        compact.Metadata[ApplyCompactNode.CompressedCountKey].Should().Be(2);
        compact.Metadata[ApplyCompactNode.CompactAnchorMessageIdKey].Should().Be(anchor.Id.ToString());
    }

    [Fact]
    public async Task ApplyCompactUseScribanInvalid_FailsAndLeavesFragmentsUnchanged()
    {
        var chat = ChatWith(Msg(Sender.User, "one"), Msg(Sender.AI, "two"));
        var anchor = CreateAnchor(chat, 2, "HANDOFF");
        chat.AddMessage(anchor);
        chat.AddMessage(Msg(Sender.User, "latest"));
        var context = Pre(chat);
        await new AppendChatMessagesNode().ExecuteAsync(context);
        var before = context.Env.Transient.Fragments.Select(fragment => fragment.Message.Content).ToList();

        var result = await new ApplyCompactNode
        {
            UseScriban = true,
            Template = "{{ missing_value }}"
        }.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.TemplateRenderError);
        result.Details.Should().NotBeNullOrWhiteSpace();
        context.Env.Transient.Fragments.Select(fragment => fragment.Message.Content)
            .Should().Equal(before);
    }
}
