using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ShimmerChat.Singletons;
using ShimmerChatLib;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

public class FileMessageStoreTreeTests : MessageStoreTreeTestBase
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ShimmerChatTests", Guid.NewGuid().ToString("N"));

    protected override IMessageStoreService CreateStore() => new FileMessageStoreService(_root);

    public override void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}

public class LiteDBMessageStoreTreeTests : MessageStoreTreeTestBase
{
    private readonly LiteDatabase _database = new(":memory:");

    protected override IMessageStoreService CreateStore() => new LiteDBMessageStoreService(_database);

    public override void Dispose() => _database.Dispose();
}

/// <summary>
/// 消息存储不再承载会话顺序：节点按 Message.Id 存取，树顺序完全由节点自身的
/// Parent/Children/ActiveChild 与 Chat 的根分支保存。两种实现都必须完整保留树字段。
/// </summary>
public abstract class MessageStoreTreeTestBase : IDisposable
{
    protected abstract IMessageStoreService CreateStore();

    public abstract void Dispose();

    private static readonly DateTime BaseTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Message NewMessage(
        string content,
        Guid? id = null,
        Guid? parentId = null,
        Guid? activeChildId = null,
        params Guid[] children) => new()
    {
        Id = id ?? Guid.NewGuid(),
        sender = Sender.User,
        timestamp = BaseTime,
        Content = content,
        ParentId = parentId,
        ActiveChildId = activeChildId,
        Children = children.ToList()
    };

    [Fact]
    public void InsertAndGet_RoundTripsCompleteStateAndTreeFields()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var message = NewMessage("full", id: Guid.NewGuid(), parentId: parentId,
            activeChildId: childId, children: [childId]);
        message.ToolCalls = [new SharperLLM.API.ToolCall { id = "c1", name = "tool", arguments = "{}" }];
        message.Images = [MessageImage.FromBase64("QUJD", "image/png")];

        store.InsertMessage(chatGuid, message);
        var loaded = store.GetMessage(chatGuid, message.Id);

        loaded.Should().NotBeNull();
        loaded!.Content.Should().Be("full");
        loaded.ParentId.Should().Be(parentId);
        loaded.Children.Should().Equal(childId);
        loaded.ActiveChildId.Should().Be(childId);
        loaded.ToolCalls.Should().ContainSingle(call => call.id == "c1");
        loaded.Images.Should().ContainSingle(image => image.Base64 == "QUJD");
    }

    [Fact]
    public void GetMessages_ReturnsAllNodesAndSupportsSkipTake()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        for (int i = 0; i < 5; i++)
            store.InsertMessage(chatGuid, NewMessage($"m{i}"));

        store.GetMessageCount(chatGuid).Should().Be(5);
        store.GetMessages(chatGuid, 0, 10).Select(m => m.Content).Should().BeEquivalentTo("m0", "m1", "m2", "m3", "m4");
        store.GetMessages(chatGuid, 1, 2).Should().HaveCount(2);
        store.GetMessages(chatGuid, 0, 2).Select(m => m.Id)
            .Should().Equal(store.GetMessages(chatGuid, 0, 10).Take(2).Select(m => m.Id));
    }

    [Fact]
    public void Update_ReplacesPersistedCompleteState()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var message = NewMessage("before");
        store.InsertMessage(chatGuid, message);

        message.Content = "after";
        message.Children.Add(Guid.NewGuid());
        message.ActiveChildId = message.Children[0];
        message.Images = [MessageImage.FromFile("pic.png", "image/png")];
        store.UpdateMessage(chatGuid, message);

        var loaded = store.GetMessage(chatGuid, message.Id)!;
        loaded.Content.Should().Be("after");
        loaded.Children.Should().Equal(message.Children);
        loaded.ActiveChildId.Should().Be(message.ActiveChildId);
        loaded.Images.Should().ContainSingle(image => image.FileName == "pic.png");
    }

    [Fact]
    public void Update_UnknownNode_InsertsIt()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var message = NewMessage("inserted-by-update");

        store.UpdateMessage(chatGuid, message);

        store.GetMessage(chatGuid, message.Id)!.Content.Should().Be("inserted-by-update");
    }

    [Fact]
    public void InsertAndUpdate_UnpairedSurrogatesInPayload_ArePersistedAsReplacementCharacters()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var message = NewMessage("标题" + '\uD83D' + "尾巴");
        message.Metadata["nested"] = "前" + '\uDE00' + "后";

        // 持久化边界不能把非法 UTF-16 交给严格 UTF-8 / BSON 编码器：那会直接抛异常，
        // 让消息树只写进父节点引用而缺少子节点记录。
        store.InsertMessage(chatGuid, message);

        var loaded = store.GetMessage(chatGuid, message.Id)!;
        loaded.Content.Should().Be("标题\uFFFD尾巴");
        loaded.Metadata["nested"]!.ToString().Should().Be("前\uFFFD后");

        loaded.Content = "更新" + '\uD83D';
        store.UpdateMessage(chatGuid, loaded);
        store.GetMessage(chatGuid, message.Id)!.Content.Should().Be("更新\uFFFD");
    }

    [Fact]
    public void Delete_RemovesOnlyRequestedNode()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var a = NewMessage("a");
        var b = NewMessage("b");
        store.InsertMessage(chatGuid, a);
        store.InsertMessage(chatGuid, b);

        store.DeleteMessage(chatGuid, a);

        store.GetMessage(chatGuid, a.Id).Should().BeNull();
        store.GetMessage(chatGuid, b.Id).Should().NotBeNull();
        store.GetMessageCount(chatGuid).Should().Be(1);
    }

    [Fact]
    public void DeleteAll_RemovesEveryNodeForChatOnly()
    {
        var store = CreateStore();
        var chat1 = Guid.NewGuid();
        var chat2 = Guid.NewGuid();
        store.InsertMessage(chat1, NewMessage("a"));
        store.InsertMessage(chat2, NewMessage("b"));

        store.DeleteAllMessages(chat1);

        store.GetMessageCount(chat1).Should().Be(0);
        store.GetMessageCount(chat2).Should().Be(1);
    }

    [Fact]
    public void SaveTreeAndReload_PreservesHiddenBranchesAndActiveSelection()
    {
        var store = CreateStore();
        var chat = new Chat { Name = "tree" };
        var root = NewMessage("root");
        var a1 = NewMessage("a1");
        var a2 = NewMessage("a2");
        var a1Follow = NewMessage("a1-follow");
        chat.AddMessage(root);
        chat.AddMessage(a1);
        chat.AddMessage(a1Follow);
        chat.AddBranch(a1, a2);
        chat.SaveAllMessages(store);

        var reloaded = new Chat
        {
            Name = "tree",
            Guid = chat.Guid,
            RootMessageIds = chat.RootMessageIds.ToList(),
            ActiveRootMessageId = chat.ActiveRootMessageId
        };
        reloaded.LoadAllMessages(store);

        reloaded.Messages.Select(m => m.Content).Should().Equal("root", "a2");
        reloaded.TotalMessageCount.Should().Be(4);
        reloaded.FindMessage(a1Follow.Id)!.Content.Should().Be("a1-follow");
        reloaded.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void DeleteMiddleNodeAndReload_KeepsPromotedSuffix()
    {
        var store = CreateStore();
        var chat = new Chat { Name = "delete-middle" };
        var a = NewMessage("a");
        var b = NewMessage("b");
        var c = NewMessage("c");
        chat.AddMessage(a);
        chat.AddMessage(b);
        chat.AddMessage(c);
        chat.SaveAllMessages(store);

        chat.DeleteMessage(store, b);

        store.GetMessages(chat.Guid, 0, 10).Select(m => m.Content)
            .Should().BeEquivalentTo("a", "c");
        var reloaded = new Chat
        {
            Name = chat.Name,
            Guid = chat.Guid,
            RootMessageIds = chat.RootMessageIds.ToList(),
            ActiveRootMessageId = chat.ActiveRootMessageId
        };
        reloaded.LoadAllMessages(store);
        reloaded.Messages.Select(m => m.Content).Should().Equal("a", "c");
        reloaded.ValidateTree().Should().BeNull();
    }

    [Fact]
    public void LegacyMessage_RoundTripsThroughStoreWithoutLosingVersions()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var json = """
        {
          "Id": "11111111-1111-1111-1111-111111111111",
          "sender": "AI",
          "timestamp": "2025-06-04T12:00:00Z",
          "Order": 4,
          "_currentVersionIndex": 1,
          "_versions": [
            { "Content": "v1" },
            { "Content": "v2" }
          ],
          "Metadata": { "legacy": "yes" }
        }
        """;
        var legacy = JsonConvert.DeserializeObject<Message>(json)!;

        store.InsertMessage(chatGuid, legacy);
        var loaded = store.GetMessage(chatGuid, legacy.Id)!;
        var loadedJson = JObject.Parse(JsonConvert.SerializeObject(loaded));

        loaded.Content.Should().Be("v2");
        loadedJson["_versions"]!.Should().HaveCount(2);
        loadedJson["_currentVersionIndex"]!.Value<int>().Should().Be(1);
        loadedJson["Order"]!.Value<long>().Should().Be(4);
        loadedJson["Metadata"]!["legacy"]!.Value<string>().Should().Be("yes");
    }

    [Fact]
    public void ChatLoadAllMessages_MigratesLegacyStoreDataAndPersistsTree()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = JsonConvert.DeserializeObject<Message>
        ($$"""
        {
          "Id": "{{firstId}}",
          "sender": "AI",
          "timestamp": "2025-01-01T00:00:00Z",
          "Order": 0,
          "_currentVersionIndex": 1,
          "_versions": [
            { "Content": "v1" },
            { "Content": "v2" }
          ]
        }
        """)!;
        var second = JsonConvert.DeserializeObject<Message>
        ($$"""
        {
          "Id": "{{secondId}}",
          "sender": "User",
          "timestamp": "2025-01-02T00:00:00Z",
          "Order": 1,
          "_currentVersionIndex": 0,
          "_versions": [ { "Content": "next" } ]
        }
        """)!;
        store.InsertMessage(chatGuid, first);
        store.InsertMessage(chatGuid, second);
        var chat = new Chat { Name = "legacy", Guid = chatGuid };

        chat.LoadAllMessages(store);

        chat.Messages.Select(m => m.Content).Should().Equal("v2", "next");
        chat.Messages[0].Id.Should().Be(firstId);
        chat.TotalMessageCount.Should().Be(3);
        chat.ValidateTree().Should().BeNull();

        var reloaded = new Chat
        {
            Name = "legacy",
            Guid = chatGuid,
            RootMessageIds = chat.RootMessageIds.ToList(),
            ActiveRootMessageId = chat.ActiveRootMessageId
        };
        reloaded.LoadAllMessages(store);
        reloaded.Messages.Select(m => m.Content).Should().Equal("v2", "next");
        reloaded.ValidateTree().Should().BeNull();
    }
}
