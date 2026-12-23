using FluentAssertions;
using Xunit;

namespace ShimmerChatLib.Tests;

/// <summary>
/// 写代际保护：一次生成/页面加载接管 Chat 后，旧 Chat 快照与旧异步流里的写入必须显式失败，
/// 不能再用过期的 Parent.Children 覆盖新分支。
/// </summary>
public class ChatWriteFenceTests
{
    private static Message Msg(string content) => new()
    {
        sender = Sender.User,
        timestamp = DateTime.UtcNow,
        Content = content
    };

    [Fact]
    public void ReloadedChatInstance_InvalidatesEarlierSnapshot()
    {
        var oldChat = new Chat { Name = "old" };
        oldChat.AddMessage(Msg("old-root"));
        oldChat.ClaimWriteLease();

        var reloaded = new Chat { Name = "reloaded", Guid = oldChat.Guid };
        reloaded.ClaimWriteLease();

        var act = () => oldChat.AddMessage(Msg("stale-child"));

        act.Should().Throw<ChatWriteConflictException>()
            .Which.ChatGuid.Should().Be(oldChat.Guid);
        reloaded.Messages.Should().BeEmpty("旧快照的写入不应进入新实例");
    }

    [Fact]
    public void GenerationScope_IsNotRevivedByNewClaimOnTheSameChatObject()
    {
        var chat = new Chat { Name = "same-object" };
        chat.AddMessage(Msg("root"));
        var oldLease = chat.ClaimWriteLease();

        using (ChatWriteCoordinator.Enter(oldLease))
        {
            chat.AddMessage(Msg("old-generation-child"));

            var newLease = chat.ClaimWriteLease();
            newLease.IsCurrent.Should().BeTrue();
            oldLease.IsCurrent.Should().BeFalse();

            // 旧生成作用域即使仍持有同一个 Chat 对象，也不能借新代际写下去。
            var staleAct = () => chat.AddMessage(Msg("stale-after-new-generation"));
            staleAct.Should().Throw<ChatWriteConflictException>();

            // 新生成作用域可以正常写。
            using (ChatWriteCoordinator.Enter(newLease))
                chat.AddMessage(Msg("new-generation-child"));
        }

        chat.Messages.Select(m => m.Content).Should().Equal("root", "old-generation-child", "new-generation-child");
    }

    [Fact]
    public void StaleSnapshot_SaveMessageThrowsInsteadOfOverwritingParent()
    {
        var chat = new Chat { Name = "store" };
        var store = new InMemoryMessageStore();
        var root = Msg("root");
        var ai = Msg("ai");
        chat.AddMessage(root);
        chat.AddMessage(ai);
        chat.SaveAllMessages(store);

        var fresh = new Chat { Name = "store", Guid = chat.Guid };
        fresh.LoadAllMessages(store);

        var branch = Msg("new-branch");
        fresh.AddBranch(ai, branch);
        fresh.SaveMessage(store, branch);
        store.GetMessage(chat.Guid, root.Id)!.Children.Should().Equal(ai.Id, branch.Id);

        // 旧快照保存 AI 节点时也会顺便保存父节点；这里必须先被拦下，不能覆盖父节点刚加入的分支。
        var staleSave = () => chat.SaveMessage(store, ai);
        staleSave.Should().Throw<ChatWriteConflictException>();

        var storedParent = store.GetMessage(chat.Guid, root.Id)!;
        storedParent.Children.Should().Contain(branch.Id);
        storedParent.Children.Should().Contain(ai.Id);

        var reloaded = new Chat { Name = "store", Guid = chat.Guid };
        reloaded.LoadAllMessages(store);
        reloaded.ValidateTree().Should().BeNull();
        reloaded.Messages.Select(m => m.Content).Should().Equal("root", "new-branch");
    }

    /// <summary>测试用的最小消息存储：按节点 Id 存取，行为与真实实现一致。</summary>
    private sealed class InMemoryMessageStore : Interface.IMessageStoreService
    {
        private readonly Dictionary<Guid, Dictionary<Guid, Message>> _store = new();

        public void InsertMessage(Guid chatGuid, Message message)
        {
            if (!_store.TryGetValue(chatGuid, out var messages))
                _store[chatGuid] = messages = new Dictionary<Guid, Message>();
            messages[message.Id] = Clone(message);
        }

        public void UpdateMessage(Guid chatGuid, Message message)
        {
            if (!_store.TryGetValue(chatGuid, out var messages))
                _store[chatGuid] = messages = new Dictionary<Guid, Message>();
            messages[message.Id] = Clone(message);
        }

        public void DeleteMessage(Guid chatGuid, Message message)
        {
            if (_store.TryGetValue(chatGuid, out var messages))
                messages.Remove(message.Id);
        }

        public Message? GetMessage(Guid chatGuid, Guid messageGuid)
        {
            if (_store.TryGetValue(chatGuid, out var messages)
                && messages.TryGetValue(messageGuid, out var message))
            {
                return Clone(message);
            }
            return null;
        }

        public List<Message> GetMessages(Guid chatGuid, int skip, int take)
            => _store.TryGetValue(chatGuid, out var messages)
                ? messages.Values.Skip(skip).Take(take).Select(Clone).ToList()
                : new List<Message>();

        public int GetMessageCount(Guid chatGuid)
            => _store.TryGetValue(chatGuid, out var messages) ? messages.Count : 0;

        public void DeleteAllMessages(Guid chatGuid) => _store.Remove(chatGuid);

        public IEnumerable<Guid> GetAllChatGuids() => _store.Keys;

        private static Message Clone(Message message)
            => Newtonsoft.Json.JsonConvert.DeserializeObject<Message>(
                Newtonsoft.Json.JsonConvert.SerializeObject(message))!;
    }
}
