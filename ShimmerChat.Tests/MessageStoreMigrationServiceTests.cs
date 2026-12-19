using LiteDB;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ShimmerChat.Singletons;
using ShimmerChatLib;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

public class MessageStoreMigrationServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ShimmerChatTests", Guid.NewGuid().ToString("N"));
    private readonly LiteDatabase _database = new(":memory:");
    private readonly FileMessageStoreService _fileStore;
    private readonly LiteDBMessageStoreService _liteStore;
    private readonly MessageStoreMigrationService _service;

    public MessageStoreMigrationServiceTests()
    {
        _fileStore = new FileMessageStoreService(_root);
        _liteStore = new LiteDBMessageStoreService(_database);
        _service = new MessageStoreMigrationService(
            _fileStore, _liteStore, NullLogger<MessageStoreMigrationService>.Instance);
    }

    public void Dispose()
    {
        _database.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    [Fact]
    public void MigrateFileToLite_PreservesLegacyVersionsAndOrderBeforeChatMigration()
    {
        var chatGuid = Guid.NewGuid();
        var legacyJson = """
        {
          "Id": "11111111-1111-1111-1111-111111111111",
          "sender": "AI",
          "timestamp": "2025-06-04T12:00:00Z",
          "Order": 2,
          "_currentVersionIndex": 1,
          "_versions": [
            { "Content": "old" },
            { "Content": "current" }
          ]
        }
        """;
        var legacy = JsonConvert.DeserializeObject<Message>(legacyJson)!;
        _fileStore.InsertMessage(chatGuid, legacy);

        var count = _service.MigrateFileToLite();

        count.Should().Be(1);
        var loaded = _liteStore.GetMessage(chatGuid, legacy.Id)!;
        loaded.Content.Should().Be("current");
        var loadedJson = JObject.Parse(JsonConvert.SerializeObject(loaded));
        loadedJson["_versions"]!.Should().HaveCount(2);
        loadedJson["_currentVersionIndex"]!.Value<int>().Should().Be(1);
        loadedJson["Order"]!.Value<long>().Should().Be(2);
    }

    [Fact]
    public void MigrateLiteToFile_PreservesTreeLinksAndCompleteState()
    {
        var chatGuid = Guid.NewGuid();
        var parent = new Message
        {
            sender = Sender.User,
            timestamp = DateTime.UtcNow,
            Content = "parent",
            Children = [Guid.NewGuid()],
            Images = [MessageImage.FromBase64("QUJD", "image/png")]
        };
        parent.ActiveChildId = parent.Children[0];
        _liteStore.InsertMessage(chatGuid, parent);

        var count = _service.MigrateLiteToFile();

        count.Should().Be(1);
        var loaded = _fileStore.GetMessage(chatGuid, parent.Id)!;
        loaded.Children.Should().Equal(parent.Children);
        loaded.ActiveChildId.Should().Be(parent.ActiveChildId);
        loaded.Images.Should().ContainSingle(image => image.Base64 == "QUJD");
    }
}
