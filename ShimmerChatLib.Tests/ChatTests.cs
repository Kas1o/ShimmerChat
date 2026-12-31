using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.API;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Interface;

namespace ShimmerChatLib.Tests;

public class ChatTests
{
    private readonly Mock<IKVDataService> _kvDataMock = new();
    private readonly Mock<IMessageStoreService> _msgStoreMock = new();

    private static Message NewMessage(
        string sender = Sender.User,
        string content = "x",
        DateTime? timestamp = null,
        Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        sender = sender,
        timestamp = timestamp ?? DateTime.UtcNow,
        Content = content
    };

    private static Message LegacyMessage(
        Guid id,
        long order,
        string sender,
        int currentIndex,
        string[] versions,
        DateTime? timestamp = null,
        string? sharedImageBase64 = null,
        string? metadataValue = null)
    {
        var versionsArray = new JArray(versions.Select(v => new JObject { ["Content"] = v }));
        var obj = new JObject
        {
            ["Id"] = id,
            ["Order"] = order,
            ["sender"] = sender,
            ["timestamp"] = (timestamp ?? DateTime.UtcNow),
            ["_currentVersionIndex"] = currentIndex,
            ["_versions"] = versionsArray
        };
        if (sharedImageBase64 != null)
        {
            obj["Images"] = new JArray(new JObject
            {
                ["MimeType"] = "image/png",
                ["Base64"] = sharedImageBase64
            });
        }
        if (metadataValue != null)
            obj["Metadata"] = new JObject { ["shared"] = metadataValue };

        return JsonConvert.DeserializeObject<Message>(obj.ToString())!;
    }

    [Fact]
    public void NewChat_HasUniqueGuidAndEmptyPath()
    {
        var c1 = new Chat { Name = "Chat1" };
        var c2 = new Chat { Name = "Chat2" };

        c1.Guid.Should().NotBe(c2.Guid);
        c1.Messages.Should().BeEmpty();
        c1.RootMessageIds.Should().BeEmpty();
        c1.ActiveRootMessageId.Should().BeNull();
        c1.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void SaveAndLoad_PreservesTreeSelection()
    {
        var chat = new Chat { Name = "SaveTest" };
        var first = NewMessage(content: "first");
        var second = NewMessage(Sender.AI, content: "second");
        chat.AddMessage(first);
        chat.AddMessage(second);
        string? writtenJson = null;
        _kvDataMock.Setup(k => k.Write("Chats", chat.Guid.ToString(), It.IsAny<string>()))
            .Callback<string, string, string>((_, _, json) => writtenJson = json);

        chat.Save(_kvDataMock.Object);
        _kvDataMock.Setup(k => k.Read("Chats", chat.Guid.ToString())).Returns(writtenJson);

        var loaded = Chat.Load(chat.Guid, _kvDataMock.Object);

        loaded.Name.Should().Be("SaveTest");
        loaded.RootMessageIds.Should().Equal(first.Id);
        loaded.ActiveRootMessageId.Should().Be(first.Id);
        loaded.Messages.Should().BeEmpty(); // Load 只恢复摘要，不加载消息节点
    }

    [Fact]
    public void Load_NotFound_Throws()
    {
        _kvDataMock.Setup(k => k.Read("Chats", It.IsAny<string>())).Returns((string?)null);

        var act = () => Chat.Load(Guid.NewGuid(), _kvDataMock.Object);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void SummaryLoadedChat_CannotMutateTreeBeforeMessagesAreLoaded()
    {
        var original = new Chat { Name = "loaded-summary" };
        original.AddMessage(NewMessage(content: "root"));
        var json = JsonConvert.SerializeObject(original);
        _kvDataMock.Setup(k => k.Read("Chats", original.Guid.ToString())).Returns(json);
        var loaded = Chat.Load(original.Guid, _kvDataMock.Object);

        var act = () => loaded.AddMessage(NewMessage(Sender.AI, "child"));

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void AddMessage_BuildsLinearChain()
    {
        var chat = new Chat { Name = "Test" };
        var first = NewMessage(content: "one");
        var second = NewMessage(Sender.AI, content: "two");

        chat.AddMessage(first);
        chat.AddMessage(second);

        chat.RootMessageIds.Should().Equal(first.Id);
        chat.ActiveRootMessageId.Should().Be(first.Id);
        first.ParentId.Should().BeNull();
        first.Children.Should().Equal(second.Id);
        first.ActiveChildId.Should().Be(second.Id);
        second.ParentId.Should().Be(first.Id);
        second.Children.Should().BeEmpty();
        chat.Messages.Should().Equal(first, second);
        chat.TotalMessageCount.Should().Be(2);
        chat.MessageCount.Should().Be(2);
        chat.LastMessagePreview.Should().Be("two");
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void AddMessage_RejectsNodeThatAlreadyHasChildren()
    {
        var chat = new Chat { Name = "Test" };
        var node = NewMessage();
        node.Children.Add(Guid.NewGuid());

        var act = () => chat.AddMessage(node);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void AddBranch_CreatesSiblingAndPreservesOldSubtree()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "q");
        var ai = NewMessage(Sender.AI, content: "a1");
        var followUp = NewMessage(content: "follow");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        chat.AddMessage(followUp);

        var branch = NewMessage(Sender.AI, content: "a2");
        chat.AddBranch(ai, branch);

        user.Children.Should().Equal(ai.Id, branch.Id);
        user.ActiveChildId.Should().Be(branch.Id);
        ai.Children.Should().Equal(followUp.Id);
        ai.ParentId.Should().Be(user.Id);
        branch.ParentId.Should().Be(user.Id);
        branch.Children.Should().BeEmpty();
        chat.Messages.Should().Equal(user, branch);
        chat.TotalMessageCount.Should().Be(4); // 旧分支的 followUp 仍在树中，但不在活动路径
        chat.FindMessage(followUp.Id).Should().BeSameAs(followUp);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void AddBranch_AtRootCreatesRootSibling()
    {
        var chat = new Chat { Name = "Test" };
        var greeting1 = NewMessage(Sender.AI, "hi");
        var greeting2 = NewMessage(Sender.AI, "hello");
        chat.AddMessage(greeting1);

        chat.AddBranch(greeting1, greeting2);

        chat.RootMessageIds.Should().Equal(greeting1.Id, greeting2.Id);
        chat.ActiveRootMessageId.Should().Be(greeting2.Id);
        chat.Messages.Should().Equal(greeting2);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void AddBranch_AiMessageWithToolCalls_KeepsOldToolResultChainAndStartsNewBranchEmpty()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "run tool");
        var assistant = NewMessage(Sender.AI, content: "");
        assistant.ToolCalls =
        [
            new SharperLLM.API.ToolCall { id = "c1", name = "tool", arguments = "{}" }
        ];
        var toolResult = NewMessage(Sender.ToolResult, content: "result");
        toolResult.ApiMessageId = "c1";
        chat.AddMessage(user);
        chat.AddMessage(assistant);
        chat.AddMessage(toolResult);

        var branch = NewMessage(Sender.AI, content: "");
        chat.AddBranch(assistant, branch);

        chat.Messages.Should().Equal(user, branch);
        branch.ToolCalls.Should().BeNull();
        branch.Children.Should().BeEmpty();
        assistant.ToolCalls.Should().ContainSingle(call => call.id == "c1");
        assistant.Children.Should().Equal(toolResult.Id);
        toolResult.ParentId.Should().Be(assistant.Id);
        user.Children.Should().Equal(assistant.Id, branch.Id);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void SelectBranch_SwitchesWholeSuffixAndRemembersEachBranchPosition()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "q");
        var a1 = NewMessage(Sender.AI, content: "a1");
        var a1Next = NewMessage(content: "a1 next");
        var a2 = NewMessage(Sender.AI, content: "a2");
        var a2Next = NewMessage(content: "a2 next");
        chat.AddMessage(user);
        chat.AddMessage(a1);
        chat.AddMessage(a1Next);
        chat.AddBranch(a1, a2);
        chat.AddMessage(a2Next);

        chat.Messages.Should().Equal(user, a2, a2Next);
        chat.SelectBranch(a1);
        chat.Messages.Should().Equal(user, a1, a1Next);
        chat.GetSiblingMessages(a1).Should().Equal(a1, a2);
        chat.GetSiblingIndex(a2).Should().Be(1);

        chat.SelectBranch(a2);
        chat.Messages.Should().Equal(user, a2, a2Next);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void SelectBranch_RejectsMessageFromAnotherChat()
    {
        var chat = new Chat { Name = "Test" };
        chat.AddMessage(NewMessage());

        var foreign = NewMessage();
        var act = () => chat.SelectBranch(foreign);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void EditingNodeInPlace_KeepsChildrenBranchesAndSiblingState()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(Sender.AI, "old root");
        var branchRoot = NewMessage(Sender.AI, "other root");
        var child1 = NewMessage(Sender.User, "child");
        var child2 = NewMessage(Sender.User, "other child");
        chat.AddMessage(root);
        chat.AddMessage(child1);
        chat.AddBranch(child1, child2);
        chat.AddBranch(root, branchRoot);
        chat.SelectBranch(root);

        root.Content = "edited root";
        root.Thinking = "edited thinking";

        root.Content.Should().Be("edited root");
        root.Children.Should().Equal(child1.Id, child2.Id);
        root.ActiveChildId.Should().Be(child2.Id);
        chat.RootMessageIds.Should().Equal(root.Id, branchRoot.Id);
        chat.Messages.Should().Equal(root, child2);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void AddEditedBranch_CreatesSelectedSiblingCopyAndKeepsOriginalSubtree()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "ask");
        var ai = NewMessage(Sender.AI, content: "original answer");
        ai.Thinking = "original thinking";
        ai.ToolCalls =
        [
            new SharperLLM.API.ToolCall { id = "c1", name = "tool", arguments = "{}" }
        ];
        ai.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        ai.Metadata["source"] = "test";
        ai.ApiMessageId = "api-1";
        var followUp = NewMessage(content: "follow up");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        chat.AddMessage(followUp);

        var branch = chat.AddEditedBranch(_msgStoreMock.Object, ai, "edited answer", "edited thinking");

        branch.Id.Should().NotBe(ai.Id);
        branch.ParentId.Should().Be(user.Id);
        branch.Content.Should().Be("edited answer");
        branch.Thinking.Should().Be("edited thinking");
        branch.sender.Should().Be(Sender.AI);
        branch.timestamp.Should().Be(ai.timestamp);
        branch.ApiMessageId.Should().Be("api-1");
        branch.ToolCalls.Should().ContainSingle(call => call.id == "c1");
        branch.ToolCalls.Should().NotBeSameAs(ai.ToolCalls);
        branch.Images.Should().ContainSingle();
        branch.Images.Should().NotBeSameAs(ai.Images);
        branch.Metadata["source"].Should().Be("test");
        branch.Metadata.Should().NotBeSameAs(ai.Metadata);
        branch.Children.Should().BeEmpty();
        branch.ActiveChildId.Should().BeNull();

        // 原消息及其后续链完全不受影响
        ai.Content.Should().Be("original answer");
        ai.Thinking.Should().Be("original thinking");
        ai.Children.Should().Equal(followUp.Id);
        followUp.ParentId.Should().Be(ai.Id);

        user.Children.Should().Equal(ai.Id, branch.Id);
        user.ActiveChildId.Should().Be(branch.Id);
        chat.Messages.Should().Equal(user, branch);
        chat.FindMessage(followUp.Id).Should().BeSameAs(followUp);
        chat.TotalMessageCount.Should().Be(4);
        chat.ValidateTree().Should().BeNull();

        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, branch), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, user), Times.Once);
    }

    [Fact]
    public void AddEditedBranch_AtRoot_AppendsRootSiblingAndSelectsIt()
    {
        var chat = new Chat { Name = "Test" };
        var greeting1 = NewMessage(Sender.AI, "hi");
        var greeting2 = NewMessage(Sender.AI, "hello");
        var followUp = NewMessage(content: "after");
        chat.AddMessage(greeting1);
        chat.AddMessage(followUp);
        chat.AddBranch(greeting1, greeting2);

        var branch = chat.AddEditedBranch(_msgStoreMock.Object, greeting2, "edited hello", "thinking");

        chat.RootMessageIds.Should().Equal(greeting1.Id, greeting2.Id, branch.Id);
        chat.ActiveRootMessageId.Should().Be(branch.Id);
        chat.Messages.Should().Equal(branch);
        chat.FindMessage(followUp.Id).Should().BeSameAs(followUp);
        greeting1.Children.Should().Equal(followUp.Id);
        chat.ValidateTree().Should().BeNull();

        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, branch), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, It.IsAny<Message>()), Times.Never);
    }

    [Fact]
    public void AddEditedBranch_RejectsMessageFromAnotherChat()
    {
        var chat = new Chat { Name = "Test" };
        var source = NewMessage();
        chat.AddMessage(source);
        var foreign = NewMessage();

        var act = () => chat.AddEditedBranch(_msgStoreMock.Object, foreign, "edited", null);

        act.Should().Throw<InvalidOperationException>();
        chat.Messages.Should().Equal(source);
        chat.TotalMessageCount.Should().Be(1);
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.VerifyNoOtherCalls();
    }

    [Fact]
    public void AddEditedBranch_RejectsGeneratingSource()
    {
        var chat = new Chat { Name = "Test" };
        var source = NewMessage(Sender.AI, "partial");
        chat.AddMessage(source);
        source.GenerationState = MessageGenerationState.Generating;

        var act = () => chat.AddEditedBranch(_msgStoreMock.Object, source, "edited", null);

        act.Should().Throw<InvalidOperationException>();
        chat.Messages.Should().Equal(source);
        source.Content.Should().Be("partial");
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.VerifyNoOtherCalls();
    }

    [Fact]
    public void AddEditedBranch_StorageFailure_RollsBackTreeAndRethrows()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "q");
        var ai = NewMessage(Sender.AI, "original");
        var followUp = NewMessage(content: "next");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        chat.AddMessage(followUp);
        _msgStoreMock.Setup(m => m.InsertMessage(chat.Guid, It.IsAny<Message>()))
            .Throws(new IOException("disk full"));

        var act = () => chat.AddEditedBranch(_msgStoreMock.Object, ai, "edited", "thinking");

        act.Should().Throw<IOException>().WithMessage("disk full");
        user.Children.Should().Equal(ai.Id);
        user.ActiveChildId.Should().Be(ai.Id);
        ai.Content.Should().Be("original");
        chat.Messages.Should().Equal(user, ai, followUp);
        chat.TotalMessageCount.Should().Be(3);
        chat.LastMessagePreview.Should().Be("next");
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, It.IsAny<Message>()), Times.Once);
    }

    [Fact]
    public void AddEditedBranch_ParentUpdateFailure_RollsBackAndDeletesInsertedBranch()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "q");
        var ai = NewMessage(Sender.AI, "original");
        chat.AddMessage(user);
        chat.AddMessage(ai);

        Message? inserted = null;
        _msgStoreMock.Setup(m => m.InsertMessage(chat.Guid, It.IsAny<Message>()))
            .Callback<Guid, Message>((_, message) => inserted = message);
        _msgStoreMock.Setup(m => m.UpdateMessage(chat.Guid, user))
            .Throws(new IOException("parent write failed"));

        var act = () => chat.AddEditedBranch(_msgStoreMock.Object, ai, "edited", null);

        act.Should().Throw<IOException>().WithMessage("parent write failed");
        inserted.Should().NotBeNull();
        inserted!.Content.Should().Be("edited");
        user.Children.Should().Equal(ai.Id);
        user.ActiveChildId.Should().Be(ai.Id);
        chat.Messages.Should().Equal(user, ai);
        chat.TotalMessageCount.Should().Be(2);
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, inserted), Times.Once);
    }

    [Fact]
    public void ApplyMessageEdit_UpdatesAllEditableFieldsAndPersists()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage("user", "q");
        var ai = NewMessage(Sender.AI, "original");
        ai.Thinking = "old thinking";
        chat.AddMessage(user);
        chat.AddMessage(ai);
        _msgStoreMock.Setup(m => m.GetMessage(chat.Guid, ai.Id)).Returns(ai);

        var draft = MessageEditDraft.FromMessage(ai);
        draft.Sender = Sender.ToolResult;
        draft.Timestamp = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Local);
        draft.Content = "edited content";
        draft.Thinking = "edited thinking";
        draft.ApiMessageId = "api-9";
        draft.ToolCalls =
        [
            new ToolCall { name = "tool", id = "call-1", arguments = "{\"a\":1}", index = 2 }
        ];
        draft.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        draft.CustomProperties = new Dictionary<string, object> { ["cp"] = 1 };
        draft.ProviderData = new Dictionary<string, string> { ["p"] = "v" };
        draft.GenerationMetadata = new Dictionary<string, object> { ["g"] = true };
        draft.Metadata = new Dictionary<string, object> { ["m"] = "value" };

        var result = chat.ApplyMessageEdit(_msgStoreMock.Object, ai, draft);

        result.Should().BeSameAs(ai);
        ai.sender.Should().Be(Sender.ToolResult);
        ai.timestamp.Should().Be(draft.Timestamp);
        ai.Content.Should().Be("edited content");
        ai.Thinking.Should().Be("edited thinking");
        ai.ApiMessageId.Should().Be("api-9");
        ai.ToolCalls.Should().ContainSingle(call =>
            call.name == "tool" && call.id == "call-1" && call.index == 2);
        ai.ToolCalls.Should().NotBeSameAs(draft.ToolCalls);
        ai.Images.Should().ContainSingle(image => image.Base64 == "QUJD");
        ai.Images.Should().NotBeSameAs(draft.Images);
        ai.CustomProperties!["cp"].Should().Be(1);
        ai.ProviderData!["p"].Should().Be("v");
        ai.GenerationMetadata!["g"].Should().Be(true);
        ai.Metadata["m"].Should().Be("value");
        ai.ParentId.Should().Be(user.Id);
        ai.Children.Should().BeEmpty();
        chat.ValidateTree().Should().BeNull();

        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, ai), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, user), Times.Once);
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, It.IsAny<Message>()), Times.Never);
    }

    [Fact]
    public void ApplyMessageEdit_ChangingIdRemapsTreeAndPersists()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage("user", "q");
        var ai = NewMessage(Sender.AI, "answer");
        var follow = NewMessage("user", "next");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        chat.AddMessage(follow);
        var oldId = ai.Id;
        var newId = Guid.NewGuid();
        var draft = MessageEditDraft.FromMessage(ai);
        draft.Id = newId;
        draft.Content = "edited answer";

        var result = chat.ApplyMessageEdit(_msgStoreMock.Object, ai, draft);

        result.Id.Should().Be(newId);
        chat.FindMessage(oldId).Should().BeNull();
        chat.FindMessage(newId).Should().BeSameAs(ai);
        user.Children.Should().Equal(newId);
        user.ActiveChildId.Should().Be(newId);
        follow.ParentId.Should().Be(newId);
        ai.Children.Should().Equal(follow.Id);
        ai.Content.Should().Be("edited answer");
        chat.Messages.Should().Equal(user, ai, follow);
        chat.TotalMessageCount.Should().Be(3);
        chat.ValidateTree().Should().BeNull();

        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, ai), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, user), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, follow), Times.Once);
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, It.Is<Message>(m => m.Id == oldId)), Times.Once);
    }

    [Fact]
    public void ApplyMessageEdit_ChangingRootIdRemapsRootListAndPersists()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(Sender.AI, "greeting");
        var child = NewMessage("user", "hi");
        chat.AddMessage(root);
        chat.AddMessage(child);
        var oldId = root.Id;
        var newId = Guid.NewGuid();
        var draft = MessageEditDraft.FromMessage(root);
        draft.Id = newId;

        chat.ApplyMessageEdit(_msgStoreMock.Object, root, draft);

        chat.RootMessageIds.Should().Equal(newId);
        chat.ActiveRootMessageId.Should().Be(newId);
        root.Id.Should().Be(newId);
        child.ParentId.Should().Be(newId);
        chat.Messages.Should().Equal(root, child);
        chat.ValidateTree().Should().BeNull();

        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, root), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, child), Times.Once);
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, It.Is<Message>(m => m.Id == oldId)), Times.Once);
    }

    [Fact]
    public void ApplyMessageEdit_DuplicateId_RejectsWithoutMutation()
    {
        var chat = new Chat { Name = "Test" };
        var first = NewMessage("user", "first");
        var second = NewMessage("user", "second");
        chat.AddMessage(first);
        chat.AddMessage(second);
        var draft = MessageEditDraft.FromMessage(second);
        draft.Id = first.Id;
        draft.Content = "changed";

        var act = () => chat.ApplyMessageEdit(_msgStoreMock.Object, second, draft);

        act.Should().Throw<InvalidOperationException>();
        second.Id.Should().NotBe(first.Id);
        second.Content.Should().Be("second");
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.VerifyNoOtherCalls();
    }

    [Fact]
    public void ApplyMessageEdit_EmptyId_RejectsWithoutMutation()
    {
        var chat = new Chat { Name = "Test" };
        var message = NewMessage();
        chat.AddMessage(message);
        var draft = MessageEditDraft.FromMessage(message);
        draft.Id = Guid.Empty;
        draft.Content = "changed";

        var act = () => chat.ApplyMessageEdit(_msgStoreMock.Object, message, draft);

        act.Should().Throw<ArgumentException>();
        message.Content.Should().Be("x");
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.VerifyNoOtherCalls();
    }

    [Fact]
    public void ApplyMessageEdit_StorageFailure_RollsBackFields()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage("user", "q");
        var ai = NewMessage(Sender.AI, "original");
        ai.Thinking = "old thinking";
        ai.Metadata["m"] = "old";
        chat.AddMessage(user);
        chat.AddMessage(ai);
        _msgStoreMock.Setup(m => m.GetMessage(chat.Guid, ai.Id)).Returns(ai);
        _msgStoreMock.Setup(m => m.UpdateMessage(chat.Guid, user))
            .Throws(new IOException("parent write failed"));

        var draft = MessageEditDraft.FromMessage(ai);
        draft.Content = "edited";
        draft.Thinking = "edited thinking";
        draft.Sender = Sender.ToolResult;
        draft.Metadata = new Dictionary<string, object> { ["m"] = "new" };

        var act = () => chat.ApplyMessageEdit(_msgStoreMock.Object, ai, draft);

        act.Should().Throw<IOException>().WithMessage("parent write failed");
        ai.sender.Should().Be(Sender.AI);
        ai.Content.Should().Be("original");
        ai.Thinking.Should().Be("old thinking");
        ai.Metadata["m"].Should().Be("old");
        chat.Messages.Should().Equal(user, ai);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void ApplyMessageEdit_ChangingId_StorageFailure_RollsBackIdAndTree()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage("user", "q");
        var ai = NewMessage(Sender.AI, "answer");
        var follow = NewMessage("user", "next");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        chat.AddMessage(follow);
        var oldId = ai.Id;
        var newId = Guid.NewGuid();
        _msgStoreMock.Setup(m => m.InsertMessage(chat.Guid, It.IsAny<Message>()))
            .Throws(new IOException("disk full"));
        var draft = MessageEditDraft.FromMessage(ai);
        draft.Id = newId;
        draft.Content = "edited";

        var act = () => chat.ApplyMessageEdit(_msgStoreMock.Object, ai, draft);

        act.Should().Throw<IOException>().WithMessage("disk full");
        ai.Id.Should().Be(oldId);
        chat.FindMessage(oldId).Should().BeSameAs(ai);
        chat.FindMessage(newId).Should().BeNull();
        user.Children.Should().Equal(oldId);
        user.ActiveChildId.Should().Be(oldId);
        follow.ParentId.Should().Be(oldId);
        ai.Content.Should().Be("answer");
        chat.Messages.Should().Equal(user, ai, follow);
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, It.Is<Message>(m => m.Id == newId)), Times.Once);
    }

    [Fact]
    public void ApplyMessageEdit_ChangingId_DeleteOldFailure_RollsBackAndCompensates()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage("user", "q");
        var ai = NewMessage(Sender.AI, "answer");
        var follow = NewMessage("user", "next");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        chat.AddMessage(follow);
        var oldId = ai.Id;
        var newId = Guid.NewGuid();
        _msgStoreMock.Setup(m => m.DeleteMessage(chat.Guid, It.Is<Message>(m => m.Id == oldId)))
            .Throws(new IOException("delete failed"));
        var draft = MessageEditDraft.FromMessage(ai);
        draft.Id = newId;
        draft.Content = "edited";

        var act = () => chat.ApplyMessageEdit(_msgStoreMock.Object, ai, draft);

        act.Should().Throw<IOException>().WithMessage("delete failed");
        ai.Id.Should().Be(oldId);
        chat.FindMessage(oldId).Should().BeSameAs(ai);
        chat.FindMessage(newId).Should().BeNull();
        user.Children.Should().Equal(oldId);
        follow.ParentId.Should().Be(oldId);
        ai.Content.Should().Be("answer");
        chat.ValidateTree().Should().BeNull();
        // 失败后尝试删除新记录并恢复旧记录
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, It.Is<Message>(m => m.Id == newId)), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, It.Is<Message>(m => m.Id == oldId)), Times.AtLeastOnce);
    }

    [Fact]
    public void AddEditedBranch_WithDraft_OverridesAllFieldsAndIgnoresDraftId()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage("user", "q");
        var ai = NewMessage(Sender.AI, "original");
        chat.AddMessage(user);
        chat.AddMessage(ai);
        var draft = MessageEditDraft.FromMessage(ai);
        draft.Id = Guid.NewGuid();
        draft.Sender = Sender.ToolResult;
        draft.Timestamp = new DateTime(2031, 2, 3, 4, 5, 6, DateTimeKind.Local);
        draft.Content = "edited";
        draft.Thinking = "think";
        draft.ApiMessageId = "api";
        draft.ToolCalls = [new ToolCall { name = "tool", id = "call", arguments = "{}", index = 1 }];
        draft.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        draft.Metadata = new Dictionary<string, object> { ["k"] = "v" };
        draft.CustomProperties = new Dictionary<string, object> { ["c"] = "d" };
        draft.ProviderData = new Dictionary<string, string> { ["p"] = "v" };
        draft.GenerationMetadata = new Dictionary<string, object> { ["g"] = 1 };

        var branch = chat.AddEditedBranch(_msgStoreMock.Object, ai, draft);

        branch.Id.Should().NotBe(ai.Id);
        branch.Id.Should().NotBe(draft.Id);
        branch.sender.Should().Be(Sender.ToolResult);
        branch.timestamp.Should().Be(draft.Timestamp);
        branch.Content.Should().Be("edited");
        branch.Thinking.Should().Be("think");
        branch.ApiMessageId.Should().Be("api");
        branch.ToolCalls.Should().ContainSingle(call => call.name == "tool" && call.id == "call");
        branch.Images.Should().ContainSingle(image => image.Base64 == "QUJD");
        branch.Metadata["k"].Should().Be("v");
        branch.CustomProperties!["c"].Should().Be("d");
        branch.ProviderData!["p"].Should().Be("v");
        branch.GenerationMetadata!["g"].Should().Be(1);
        branch.Children.Should().BeEmpty();

        ai.Content.Should().Be("original");
        ai.sender.Should().Be(Sender.AI);
        user.Children.Should().Equal(ai.Id, branch.Id);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void InsertMessageAtActiveIndex_WrapsFollowingBranches()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage(content: "q");
        var ai1 = NewMessage(Sender.AI, content: "a1");
        var ai2 = NewMessage(Sender.AI, content: "a2");
        chat.AddMessage(user);
        chat.AddMessage(ai1);
        chat.AddBranch(ai1, ai2);

        var inserted = NewMessage(Sender.System, content: "inserted");
        chat.InsertMessageAtActiveIndex(1, inserted);

        chat.Messages.Select(m => m.Content).Should().Equal("q", "inserted", "a2");
        user.Children.Should().Equal(inserted.Id);
        user.ActiveChildId.Should().Be(inserted.Id);
        inserted.Children.Should().Equal(ai1.Id, ai2.Id);
        inserted.ActiveChildId.Should().Be(ai2.Id);
        ai1.ParentId.Should().Be(inserted.Id);
        ai2.ParentId.Should().Be(inserted.Id);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void InsertMessageAtActiveIndex_AtZeroWrapsAllRoots()
    {
        var chat = new Chat { Name = "Test" };
        var root1 = NewMessage(Sender.AI, "g1");
        var root2 = NewMessage(Sender.AI, "g2");
        chat.AddMessage(root1);
        chat.AddBranch(root1, root2);

        var inserted = NewMessage(Sender.System, "anchor");
        chat.InsertMessageAtActiveIndex(0, inserted);

        chat.RootMessageIds.Should().Equal(inserted.Id);
        inserted.Children.Should().Equal(root1.Id, root2.Id);
        inserted.ActiveChildId.Should().Be(root2.Id);
        chat.Messages.Select(m => m.Content).Should().Equal("anchor", "g2");
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void InsertMessageAtActiveIndex_AtEndAppendsChild()
    {
        var chat = new Chat { Name = "Test" };
        var user = NewMessage();
        var ai = NewMessage(Sender.AI, "a");
        chat.AddMessage(user);
        chat.AddMessage(ai);

        var appended = NewMessage(content: "next");
        chat.InsertMessageAtActiveIndex(chat.Messages.Count, appended);

        ai.Children.Should().Equal(appended.Id);
        ai.ActiveChildId.Should().Be(appended.Id);
        chat.Messages.Last().Should().Be(appended);
    }

    [Fact]
    public void InsertMessageAtActiveIndex_OutOfRange_Throws()
    {
        var chat = new Chat { Name = "Test" };

        var act = () => chat.InsertMessageAtActiveIndex(1, NewMessage());

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DeleteMessage_Middle_PromotesChildrenAndKeepsSuffix()
    {
        var chat = new Chat { Name = "Test" };
        var a = NewMessage(content: "a");
        var b = NewMessage(Sender.AI, content: "b");
        var c = NewMessage(content: "c");
        chat.AddMessage(a);
        chat.AddMessage(b);
        chat.AddMessage(c);

        chat.DeleteMessage(_msgStoreMock.Object, b);

        chat.Messages.Should().Equal(a, c);
        a.Children.Should().Equal(c.Id);
        a.ActiveChildId.Should().Be(c.Id);
        c.ParentId.Should().Be(a.Id);
        chat.FindMessage(b.Id).Should().BeNull();
        chat.TotalMessageCount.Should().Be(2);
        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, b), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, a), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, c), Times.Once);
    }

    [Fact]
    public void DeleteMessage_WithBranches_PromotesAllBranchesInOrder()
    {
        var chat = new Chat { Name = "Test" };
        var a = NewMessage(content: "a");
        var b = NewMessage(Sender.AI, "b");
        var b1 = NewMessage(content: "b1");
        var b2 = NewMessage(content: "b2");
        chat.AddMessage(a);
        chat.AddMessage(b);
        chat.AddMessage(b1);
        chat.AddBranch(b1, b2);

        chat.DeleteMessage(null, b);

        chat.Messages.Should().Equal(a, b2);
        a.Children.Should().Equal(b1.Id, b2.Id);
        a.ActiveChildId.Should().Be(b2.Id);
        b1.ParentId.Should().Be(a.Id);
        b2.ParentId.Should().Be(a.Id);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void DeleteMessage_LastLeaf_SelectsNeighborOrNone()
    {
        var chat = new Chat { Name = "Test" };
        var a = NewMessage(content: "a");
        var b = NewMessage(Sender.AI, "b");
        chat.AddMessage(a);
        chat.AddMessage(b);

        chat.DeleteMessage(null, b);

        chat.Messages.Should().Equal(a);
        a.Children.Should().BeEmpty();
        a.ActiveChildId.Should().BeNull();
        chat.LastMessagePreview.Should().Be("a");
    }

    [Fact]
    public void DeleteSubtree_RemovesAllBranchesUnderNode()
    {
        var chat = new Chat { Name = "Test" };
        var a = NewMessage(content: "a");
        var b = NewMessage(Sender.AI, "b");
        var b1 = NewMessage(content: "b1");
        var b2 = NewMessage(content: "b2");
        chat.AddMessage(a);
        chat.AddMessage(b);
        chat.AddMessage(b1);
        chat.AddBranch(b1, b2);

        chat.CountSubtree(b).Should().Be(3);
        chat.DeleteSubtree(_msgStoreMock.Object, b);

        chat.Messages.Should().Equal(a);
        a.Children.Should().BeEmpty();
        chat.TotalMessageCount.Should().Be(1);
        chat.FindMessage(b1.Id).Should().BeNull();
        chat.FindMessage(b2.Id).Should().BeNull();
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, It.IsAny<Message>()), Times.Exactly(3));
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void DeleteSubtree_MissingMessage_Throws()
    {
        var chat = new Chat { Name = "Test" };

        var act = () => chat.DeleteSubtree(_msgStoreMock.Object, NewMessage());

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void SaveMessage_SavesNodeAndParentChildren()
    {
        var chat = new Chat { Name = "Test" };
        var parent = NewMessage(content: "parent");
        var child = NewMessage(Sender.AI, "child");
        chat.AddMessage(parent);
        chat.AddMessage(child);
        _msgStoreMock.Setup(m => m.GetMessage(chat.Guid, child.Id)).Returns((Message?)null);

        chat.SaveMessage(_msgStoreMock.Object, child);

        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, child), Times.Once);
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, parent), Times.Once);
        chat.MessageCount.Should().Be(2);
        chat.LastMessagePreview.Should().Be("child");
    }

    [Fact]
    public void SaveMessage_Existing_Updates()
    {
        var chat = new Chat { Name = "Test" };
        var msg = NewMessage();
        chat.AddMessage(msg);
        _msgStoreMock.Setup(m => m.GetMessage(chat.Guid, msg.Id)).Returns(msg);

        chat.SaveMessage(_msgStoreMock.Object, msg);

        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, msg), Times.Once);
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, msg), Times.Never);
    }

    [Fact]
    public void SaveAllMessages_SavesEveryTreeNodeIncludingHiddenBranches()
    {
        var chat = new Chat { Name = "Test" };
        var a = NewMessage(content: "a");
        var b = NewMessage(Sender.AI, "b");
        var hidden = NewMessage(Sender.AI, "hidden");
        chat.AddMessage(a);
        chat.AddMessage(b);
        chat.AddBranch(b, hidden);

        chat.SaveAllMessages(_msgStoreMock.Object);

        _msgStoreMock.Verify(m => m.DeleteAllMessages(chat.Guid), Times.Once);
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, It.IsAny<Message>()), Times.Exactly(3));
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, hidden), Times.Once);
        chat.MessageCount.Should().Be(3);
    }

    [Fact]
    public void SaveAllMessages_PersistsCompleteNodeStateAndImages()
    {
        var chat = new Chat { Name = "Test" };
        var message = NewMessage(content: "with image");
        message.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        message.ToolCalls = [new SharperLLM.API.ToolCall { id = "c1", name = "tool", arguments = "{}" }];
        chat.AddMessage(message);

        chat.SaveAllMessages(_msgStoreMock.Object);

        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid,
            It.Is<Message>(x => x.Images != null && x.Images.Count == 1 && x.ToolCalls!.Count == 1)), Times.Once);
    }

    [Fact]
    public void LoadAllMessages_LoadsNewTreeAndActivePath()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(content: "root");
        var branch1 = NewMessage(Sender.AI, "b1");
        var branch2 = NewMessage(Sender.AI, "b2");
        var follow = NewMessage(content: "follow");
        root.Children = [branch1.Id, branch2.Id];
        root.ActiveChildId = branch2.Id;
        branch1.ParentId = root.Id;
        branch2.ParentId = root.Id;
        branch2.Children = [follow.Id];
        branch2.ActiveChildId = follow.Id;
        follow.ParentId = branch2.Id;
        chat.RootMessageIds = [root.Id];
        chat.ActiveRootMessageId = root.Id;
        var all = new[] { root, branch1, branch2, follow };

        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(all.Length);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, all.Length)).Returns(all.ToList());

        chat.LoadAllMessages(_msgStoreMock.Object);

        chat.Messages.Should().Equal(root, branch2, follow);
        chat.TotalMessageCount.Should().Be(4);
        chat.MessageCount.Should().Be(4);
        chat.LastMessagePreview.Should().Be("follow");
        chat.FindMessage(branch1.Id).Should().BeSameAs(branch1);
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void LoadAllMessages_DuplicateIds_Throws()
    {
        var chat = new Chat { Name = "Test" };
        var id = Guid.NewGuid();
        var all = new List<Message>
        {
            NewMessage(id: id), NewMessage(Sender.AI, id: id)
        };
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns(all);

        var act = () => chat.LoadAllMessages(_msgStoreMock.Object);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void LoadAllMessages_MixedLegacyAndTreeMessages_ThrowsInsteadOfGuessing()
    {
        var chat = new Chat { Name = "Test" };
        var legacy = LegacyMessage(Guid.NewGuid(), 0, Sender.User, 0, ["old"]);
        var modern = NewMessage(Sender.AI, "new");
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns([legacy, modern]);

        var act = () => chat.LoadAllMessages(_msgStoreMock.Object);

        act.Should().Throw<InvalidDataException>().WithMessage("*mixes legacy*");
    }

    [Fact]
    public void LoadAllMessages_InvalidParentLink_Throws()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(content: "root");
        var child = NewMessage(Sender.AI, "child");
        root.Children = [child.Id];
        root.ActiveChildId = child.Id;
        child.ParentId = Guid.NewGuid(); // 错误的父节点
        var all = new List<Message> { root, child };
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns(all);

        var act = () => chat.LoadAllMessages(_msgStoreMock.Object);

        act.Should().Throw<InvalidDataException>().WithMessage("*invalid message tree*");
    }

    [Fact]
    public void LoadAllMessages_RepairsMissingRootsAndSavesChat()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(content: "root");
        var child = NewMessage(Sender.AI, "child");
        root.Children = [child.Id];
        root.ActiveChildId = child.Id;
        child.ParentId = root.Id;
        // RootMessageIds / ActiveRootMessageId 均缺失
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns([root, child]);

        chat.LoadAllMessages(_msgStoreMock.Object, _kvDataMock.Object);

        chat.RootMessageIds.Should().Equal(root.Id);
        chat.ActiveRootMessageId.Should().Be(root.Id);
        chat.Messages.Should().Equal(root, child);
        _kvDataMock.Verify(k => k.Write("Chats", chat.Guid.ToString(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public void LoadAllMessages_LegacyFlatData_MigratesVersionsToSiblingNodesAndKeepsSelectedChain()
    {
        var chat = new Chat { Name = "Legacy" };
        var oldFirstId = Guid.NewGuid();
        var oldSecondId = Guid.NewGuid();
        var legacyFirst = LegacyMessage(oldFirstId, 0, Sender.AI, 1, ["v1", "v2"],
            timestamp: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            sharedImageBase64: "QUJD", metadataValue: "shared");
        var legacySecond = LegacyMessage(oldSecondId, 1, Sender.User, 0, ["next"],
            timestamp: new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns([legacyFirst, legacySecond]);

        chat.LoadAllMessages(_msgStoreMock.Object);

        chat.Messages.Select(m => m.Content).Should().Equal("v2", "next");
        chat.Messages[0].Id.Should().Be(oldFirstId); // 当前选中的版本继承旧节点 Id 与后续链
        chat.Messages[1].Id.Should().Be(oldSecondId);
        chat.TotalMessageCount.Should().Be(3);
        chat.RootMessageIds.Should().HaveCount(2);
        chat.ActiveRootMessageId.Should().Be(oldFirstId);

        var selected = chat.FindMessage(oldFirstId)!;
        selected.Children.Should().Equal(oldSecondId);
        selected.ActiveChildId.Should().Be(oldSecondId);
        selected.Metadata["shared"].Should().Be("shared");
        selected.Images.Should().ContainSingle(image => image.Base64 == "QUJD");

        var oldVersion = chat.RootMessageIds
            .Select(chat.FindMessage)
            .Single(node => node != null && node.Id != oldFirstId)!;
        oldVersion.Content.Should().Be("v1");
        oldVersion.Children.Should().BeEmpty();
        oldVersion.ParentId.Should().BeNull();
        oldVersion.Metadata["shared"].Should().Be("shared"); // 旧 Message 级共享元数据复制到所有旧版本
        oldVersion.Images.Should().ContainSingle(image => image.Base64 == "QUJD");
        oldVersion.LegacyVersions.Should().BeNull();

        chat.ValidateTree().Should().BeNull();
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, It.IsAny<Message>()), Times.Exactly(3));
    }

    [Fact]
    public void LoadAllMessages_LegacyMissingOrder_SortsByTimestamp()
    {
        var chat = new Chat { Name = "LegacyNoOrder" };
        var later = LegacyMessage(Guid.NewGuid(), -1, Sender.AI, 0, ["later"],
            timestamp: new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var earlier = LegacyMessage(Guid.NewGuid(), -1, Sender.User, 0, ["earlier"],
            timestamp: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns([later, earlier]);

        chat.LoadAllMessages(_msgStoreMock.Object);

        chat.Messages.Select(m => m.Content).Should().Equal("earlier", "later");
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void LoadAllMessages_LegacySortsByOrderNotTimestamp()
    {
        var chat = new Chat { Name = "LegacyOrder" };
        var first = LegacyMessage(Guid.NewGuid(), 0, Sender.User, 0, ["first"],
            timestamp: new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var second = LegacyMessage(Guid.NewGuid(), 1, Sender.AI, 0, ["second"],
            timestamp: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns([second, first]);

        chat.LoadAllMessages(_msgStoreMock.Object);

        chat.Messages.Select(m => m.Content).Should().Equal("first", "second");
    }

    [Fact]
    public void LoadAndMigrate_LegacyChatEmbeddedMessages_BuildsTree()
    {
        var chat = new Chat { Name = "LegacyChat" };
        var legacyMsg = new Message
        {
            Id = Guid.NewGuid(),
            sender = Sender.User,
            timestamp = DateTime.UtcNow,
            Content = "legacy content"
        };
        var legacyChatData = new
        {
            Name = "LegacyChat",
            Guid = chat.Guid,
            Messages = new List<Message> { legacyMsg },
            CreateTime = DateTime.UtcNow,
            LastModifyTime = DateTime.UtcNow,
            LastMessagePreview = "",
            MessageCount = 0
        };
        var jsonWithMessages = JsonConvert.SerializeObject(legacyChatData);
        _kvDataMock.Setup(k => k.Read("Chats", chat.Guid.ToString())).Returns(jsonWithMessages);
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(0);

        var result = Chat.LoadAndMigrate(chat.Guid, _kvDataMock.Object, _msgStoreMock.Object);

        result.RootMessageIds.Should().Equal(legacyMsg.Id);
        result.ActiveRootMessageId.Should().Be(legacyMsg.Id);
        result.Messages.Should().ContainSingle(m => m.Content == "legacy content");
        result.ValidateTree().Should().BeNull();
        _msgStoreMock.Verify(m => m.UpdateMessage(chat.Guid, It.IsAny<Message>()), Times.Once);
        _kvDataMock.Verify(k => k.Write("Chats", chat.Guid.ToString(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public void LoadAndMigrate_AlreadyMigrated_SkipsWithoutWriting()
    {
        var chat = new Chat { Name = "ExistingChat" };
        var json = JsonConvert.SerializeObject(chat);
        _kvDataMock.Setup(k => k.Read("Chats", chat.Guid.ToString())).Returns(json);
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(5);

        var result = Chat.LoadAndMigrate(chat.Guid, _kvDataMock.Object, _msgStoreMock.Object);

        result.MessageCount.Should().Be(5);
        _msgStoreMock.Verify(m => m.UpdateMessage(It.IsAny<Guid>(), It.IsAny<Message>()), Times.Never);
        _msgStoreMock.Verify(m => m.InsertMessage(It.IsAny<Guid>(), It.IsAny<Message>()), Times.Never);
    }

    [Fact]
    public void SetLinearMessages_BuildsSingleChildChain()
    {
        var chat = new Chat { Name = "Virtual", Guid = Guid.NewGuid() };
        var a = NewMessage(content: "a");
        var b = NewMessage(content: "b");
        var c = NewMessage(content: "c");

        chat.SetLinearMessages([a, b, c]);

        chat.Messages.Should().Equal(a, b, c);
        chat.RootMessageIds.Should().Equal(a.Id);
        a.Children.Should().Equal(b.Id);
        b.Children.Should().Equal(c.Id);
        c.Children.Should().BeEmpty();
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void ValidateTree_DetectsInvalidActiveChild()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage();
        var child = NewMessage();
        chat.AddMessage(root);
        chat.AddMessage(child);
        root.ActiveChildId = Guid.NewGuid();

        chat.ValidateTree().Should().Contain("no valid active child");
    }

    [Fact]
    public void ValidateTree_DetectsMissingChildReference()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage();
        chat.AddMessage(root);
        root.Children.Add(Guid.NewGuid());
        root.ActiveChildId = root.Children[0];

        chat.ValidateTree().Should().Contain("references missing child");
    }

    [Fact]
    public void SaveMessage_NormalizesUnpairedSurrogateBeforePersisting()
    {
        var chat = new Chat { Name = "Test" };
        var message = NewMessage(content: "标题" + '\uD83D' + "尾巴");
        chat.AddMessage(message);

        chat.SaveMessage(_msgStoreMock.Object, message);

        message.Content.Should().Be("标题\uFFFD尾巴");
        message.Content.Should().NotContain("\uD83D");
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, message), Times.Once);
    }

    [Fact]
    public void SaveMessage_ParentUpdateFailure_CompensatesInsertedChildAndRethrows()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(content: "root");
        var child = NewMessage(Sender.ToolResult, "result");
        chat.AddMessage(root);
        chat.AddMessage(child);
        _msgStoreMock.Setup(m => m.UpdateMessage(chat.Guid, root))
            .Throws(new IOException("parent write failed"));

        var act = () => chat.SaveMessage(_msgStoreMock.Object, child);

        act.Should().Throw<IOException>().WithMessage("parent write failed");
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, child), Times.Once);
        _msgStoreMock.Verify(m => m.DeleteMessage(chat.Guid, child), Times.Once);
    }

    [Fact]
    public void LoadAllMessages_DanglingChildReference_IsPrunedWithVisibleRecovery()
    {
        var chat = new Chat { Name = "Test" };
        var root = NewMessage(content: "root");
        var ai = NewMessage(Sender.AI, "last valid");
        var missingChildId = Guid.NewGuid();
        root.Children = [ai.Id];
        root.ActiveChildId = ai.Id;
        ai.ParentId = root.Id;
        ai.Children = [missingChildId];
        ai.ActiveChildId = missingChildId;
        _msgStoreMock.Setup(m => m.GetMessageCount(chat.Guid)).Returns(2);
        _msgStoreMock.Setup(m => m.GetMessages(chat.Guid, 0, 2)).Returns([root, ai]);

        chat.LoadAllMessages(_msgStoreMock.Object, _kvDataMock.Object);

        ai.Children.Should().BeEmpty();
        ai.ActiveChildId.Should().BeNull();
        chat.Messages.Should().Equal(root, ai);
        chat.TotalMessageCount.Should().Be(2);
        chat.LastMessagePreview.Should().Be("last valid");
        chat.ValidateTree().Should().BeNull();
        // 修复必须落库，而不是每次加载都重新丢弃一次悬空引用。
        _msgStoreMock.Verify(m => m.DeleteAllMessages(chat.Guid), Times.Once);
        _msgStoreMock.Verify(m => m.InsertMessage(chat.Guid, It.IsAny<Message>()), Times.Exactly(2));
        _kvDataMock.Verify(k => k.Write("Chats", chat.Guid.ToString(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public void CreateTime_DefaultsToMinValue()
    {
        var chat = new Chat { Name = "Test" };
        chat.CreateTime.Should().Be(default);
    }

    [Fact]
    public void LastMessagePreview_DefaultsEmpty()
    {
        var chat = new Chat { Name = "Test" };
        chat.LastMessagePreview.Should().BeEmpty();
    }

    [Fact]
    public void MessageCount_DefaultsZero()
    {
        var chat = new Chat { Name = "Test" };
        chat.MessageCount.Should().Be(0);
    }
}
