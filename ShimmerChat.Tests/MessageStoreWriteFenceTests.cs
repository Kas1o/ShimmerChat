using LiteDB;
using ShimmerChat.Singletons;
using ShimmerChatLib;

namespace ShimmerChat.Tests;

/// <summary>
/// 旧生成即使绕开 Chat 直接调用消息存储，也不能覆盖新代际的消息记录。
/// </summary>
public class MessageStoreWriteFenceTests
{
    [Fact]
    public void StaleAmbientGeneration_CannotWriteThroughMessageStore()
    {
        using var database = new LiteDatabase(":memory:");
        var store = new LiteDBMessageStoreService(database);
        var chat = new Chat { Name = "store-fence" };
        var message = new Message { sender = Sender.User, timestamp = DateTime.UtcNow, Content = "old" };
        chat.AddMessage(message);
        chat.SaveAllMessages(store);

        var oldLease = chat.ClaimWriteLease();
        using (ChatWriteCoordinator.Enter(oldLease))
        {
            // 新生成接管同一 chat，推进写代际。
            chat.ClaimWriteLease();

            var act = () => store.UpdateMessage(chat.Guid, message);
            act.Should().Throw<ChatWriteConflictException>();
        }

        store.GetMessage(chat.Guid, message.Id)!.Content.Should().Be("old");
    }
}
