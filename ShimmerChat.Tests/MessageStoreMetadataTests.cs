using LiteDB;
using ShimmerChat.Singletons;
using ShimmerChatLib;
using ShimmerChatLib.Compaction;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

public class FileMessageStoreMetadataTests : MessageStoreMetadataTestBase
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ShimmerChatTests", Guid.NewGuid().ToString("N"));

    protected override IMessageStoreService CreateStore() => new FileMessageStoreService(_root);

    public override void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}

public class LiteDBMessageStoreMetadataTests : MessageStoreMetadataTestBase
{
    private readonly LiteDatabase _database = new(":memory:");

    protected override IMessageStoreService CreateStore() => new LiteDBMessageStoreService(_database);

    public override void Dispose() => _database.Dispose();
}

/// <summary>compact 数据依赖消息 Metadata 持久化，两种存储实现都必须完整保留。</summary>
public abstract class MessageStoreMetadataTestBase : IDisposable
{
    protected abstract IMessageStoreService CreateStore();

    public abstract void Dispose();

    [Fact]
    public void InsertAndReload_PreservesCompactMetadata()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var message = new Message
        {
            sender = Sender.System,
            timestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Order = 0,
            message = new SharperLLM.Util.ChatMessage { Content = "handoff" }
        };
        CompactMetadata.Write(message, new CompactData
        {
            Text = "handoff",
            Source = CompactSources.PostGenerationRequest,
            Hash = "HASH",
            CompressedCount = 3,
            CompressedThroughMessageId = Guid.NewGuid().ToString(),
            CreatedAtUtc = new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc)
        });

        store.InsertMessage(chatGuid, message);
        var loaded = store.GetMessage(chatGuid, message.Id);

        loaded.Should().NotBeNull();
        CompactMetadata.TryRead(loaded!, out var data, out var error).Should().BeTrue(error);
        data!.Source.Should().Be(CompactSources.PostGenerationRequest);
        data.CompressedCount.Should().Be(3);
        data.Hash.Should().Be("HASH");
    }

    [Fact]
    public void UpdateAndReload_PreservesMetadataChanges()
    {
        var store = CreateStore();
        var chatGuid = Guid.NewGuid();
        var message = new Message
        {
            sender = Sender.AI,
            timestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Order = 0,
            message = new SharperLLM.Util.ChatMessage { Content = "reply" }
        };
        store.InsertMessage(chatGuid, message);

        CompactMetadata.Write(message, new CompactData
        {
            Text = "summary",
            Source = CompactSources.PreGenerationAuto,
            Hash = "UPDATED",
            CompressedCount = 1,
            CompressedThroughMessageId = message.Id.ToString(),
            CreatedAtUtc = DateTime.UtcNow
        });
        store.UpdateMessage(chatGuid, message);

        var loaded = store.GetMessage(chatGuid, message.Id);
        CompactMetadata.TryRead(loaded!, out var data, out var error).Should().BeTrue(error);
        data!.Hash.Should().Be("UPDATED");
        data.Text.Should().Be("summary");
    }
}
