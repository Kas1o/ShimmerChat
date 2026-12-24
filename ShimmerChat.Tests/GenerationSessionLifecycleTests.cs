using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Moq;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChat.Singletons;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 覆盖离开对话页、重新加入、取消生成、生成完成之后继续对话的完整所有权生命周期：
/// 后台生成保持可写；取消或完成后同一 Chat 实例仍可追加消息并开启下一轮生成。
/// </summary>
public class GenerationSessionLifecycleTests
{
    private sealed class FakeKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _values = new();

        public string? Read(string spaceId, string key)
            => _values.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _values[(spaceId, key)] = value;
    }

    private sealed class InMemoryMessageStore : IMessageStoreService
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
            => _store.TryGetValue(chatGuid, out var messages)
                && messages.TryGetValue(messageGuid, out var message)
                    ? Clone(message)
                    : null;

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

    private sealed class InteractiveManager : IGenerationManagerV2
    {
        private readonly ConcurrentQueue<Turn> _turns = new();

        public Turn Enqueue(string answer, string? partial = null)
        {
            var turn = new Turn(answer, partial);
            _turns.Enqueue(turn);
            return turn;
        }

        public async Task GenerateStreamAsync(
            Agent agent, Chat chat,
            Func<ResponseEx, Task> onStreamDelta,
            Func<ResponseEx, Task> onAssistantComplete,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted = null,
            Func<Task>? onPostGenerationStarted = null,
            PipelineTreeOverrides? overrides = null,
            CancellationToken cancellationToken = default)
            => await Run(onStreamDelta, onAssistantComplete, cancellationToken);

        public Task GenerateStreamAsync(
            Agent agent, Chat chat,
            Func<ResponseEx, Task> onStreamDelta,
            Func<ResponseEx, Task> onAssistantComplete,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted,
            Func<Task>? onPostGenerationStarted,
            GenerationInvocation invocation,
            PipelineTreeOverrides? overrides = null,
            CancellationToken cancellationToken = default)
            => Run(onStreamDelta, onAssistantComplete, cancellationToken);

        private async Task Run(Func<ResponseEx, Task> onDelta, Func<ResponseEx, Task> onComplete,
            CancellationToken cancellationToken)
        {
            if (!_turns.TryDequeue(out var turn))
                throw new InvalidOperationException("No scripted generation turn is available.");

            cancellationToken.ThrowIfCancellationRequested();

            // 先把本轮 AI 消息推进到 Generating，再停住等待完成或取消。
            if (turn.Partial != null)
                await onDelta(Response(turn.Partial));

            turn.Entered.TrySetResult();

            try
            {
                await turn.Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                turn.Cancelled.TrySetResult();
                throw;
            }

            await onDelta(Response(turn.Answer));
            await onComplete(Response(turn.Answer));
            turn.Finished.TrySetResult();
        }

        private static ResponseEx Response(string content) => new()
        {
            Body = new ChatMessage { Content = content, thinking = "" },
            FinishReason = FinishReason.None
        };

        public Task GenerateAsync(Agent agent, Chat chat, Action<ResponseEx> onResponse,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted = null)
            => throw new NotSupportedException();

        public Task<PreGenerationEnv> BuildEnvironment(Agent agent, Chat chat, CancellationToken ct,
            PipelineTreeOverrides? overrides = null)
            => throw new NotSupportedException();

        public Task<PreGenerationEnv> BuildEnvironment(Agent agent, Chat chat, GenerationContext context,
            CancellationToken ct, PipelineTreeOverrides? overrides = null)
            => throw new NotSupportedException();

        public Task<PostPipelineResult> PostProcessAsync(Agent agent, ChatMessage responseMessage,
            IReadOnlyList<ContextSegment> preFragments, PersistentEnv persistentEnv,
            PostPipelineContext? roundContext = null, CancellationToken ct = default,
            PipelineTreeOverrides? overrides = null)
            => throw new NotSupportedException();
    }

    private sealed class Turn
    {
        public Turn(string answer, string? partial)
        {
            Answer = answer;
            Partial = partial;
        }

        public string Answer { get; }
        public string? Partial { get; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete() => Release.TrySetResult();
    }

    private sealed class Harness
    {
        public required FakeKV KV { get; init; }
        public required Chat Chat { get; init; }
        public required Agent Agent { get; init; }
        public required InteractiveManager Manager { get; init; }
        public required GenerationSessionService Service { get; init; }
        public required GenerationSession Session { get; init; }
        public required IMessageStoreService Store { get; init; }
        public ConcurrentQueue<string> Errors { get; } = new();

        public TaskCompletionSource WaitForCompletion()
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Session.GenerationCompleted += () => completed.TrySetResult();
            return completed;
        }

        public void AppendUserMessage(string content)
        {
            var message = new Message
            {
                sender = Sender.User,
                timestamp = DateTime.Now,
                Content = content
            };
            Chat.AddMessage(message);
            Chat.SaveMessage(Store, message);
        }
    }

    private static Harness CreateHarness()
    {
        var kv = new FakeKV();
        var chat = new Chat { Name = "lifecycle" };
        chat.AddMessage(new Message { sender = Sender.User, timestamp = DateTime.Now, Content = "hello" });
        chat.Save(kv);

        var agent = Agent.Create("agent", "");
        agent.AddChatGuid(chat.Guid);
        agent.Save(kv);

        var manager = new InteractiveManager();
        IMessageStoreService store = new InMemoryMessageStore();
        var service = new GenerationSessionService(
            manager, store, kv, Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(), Mock.Of<ILogger<GenerationSessionService>>());

        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        var harness = new Harness
        {
            KV = kv, Chat = chat, Agent = agent, Manager = manager,
            Service = service, Session = session, Store = store
        };
        session.ErrorOccurred += (message, _) => harness.Errors.Enqueue(message);
        return harness;
    }

    [Fact]
    public async Task LeaveAndRejoinThenCancel_CanAppendMessageAndStartNextGeneration()
    {
        var h = CreateHarness();
        var firstTurn = h.Manager.Enqueue("final answer", partial: "partial answer");
        var firstCompleted = h.WaitForCompletion();

        h.Service.StartGeneration(h.Session, h.Agent, h.Chat);
        await firstTurn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 中途退出对话页：列表/摘要只读加载不应影响后台生成。
        h.Agent.GetChatSummariesRange(h.KV, 0, 10).Should().ContainSingle(s => s.Guid == h.Chat.Guid);
        Chat.Load(h.Chat.Guid, h.KV).ProviderSource.Should().BeNull();

        // 重新加入仍在生成的会话：页面复用会话持有的同一 Chat 实例。
        h.Session.IsActive.Should().BeTrue();
        h.Session.Chat.Should().BeSameAs(h.Chat);

        // 取消生成：已流式写入的消息必须收尾为 Completed，不能停留在 Generating。
        await h.Service.StopGeneration(h.Chat.Guid.ToString());
        await firstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await firstTurn.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        h.Session.IsActive.Should().BeFalse();
        h.Errors.Should().BeEmpty();
        h.Chat.Messages.Last().Content.Should().Be("partial answer");
        h.Chat.Messages.Last().GenerationState.Should().Be(MessageGenerationState.Completed);

        // 取消后继续添加消息并开始下一轮生成。
        h.AppendUserMessage("next");
        var secondTurn = h.Manager.Enqueue("second answer");
        var secondCompleted = h.WaitForCompletion();
        h.Service.StartGeneration(h.Session, h.Agent, h.Chat);
        await secondTurn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        secondTurn.Complete();
        await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        h.Session.IsActive.Should().BeFalse();
        h.Errors.Should().BeEmpty();
        h.Chat.Messages.Select(m => (m.sender, m.Content)).Should().Equal(
            (Sender.User, "hello"),
            (Sender.AI, "partial answer"),
            (Sender.User, "next"),
            (Sender.AI, "second answer"));
        h.Chat.Messages.Should().OnlyContain(m => m.GenerationState == MessageGenerationState.Completed);
        h.Chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public async Task LeaveDuringGeneration_CompletesAndCanAppendMessageAndStartNextGeneration()
    {
        var h = CreateHarness();
        var firstTurn = h.Manager.Enqueue("first answer");
        var firstCompleted = h.WaitForCompletion();

        h.Service.StartGeneration(h.Session, h.Agent, h.Chat);
        await firstTurn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 中途退出对话页后再完成生成。
        h.Agent.GetChatSummariesRange(h.KV, 0, 10).Should().ContainSingle(s => s.Guid == h.Chat.Guid);
        h.Agent.GetChatSummary(h.Chat.Guid, h.KV).Name.Should().Be("lifecycle");
        Chat.Load(h.Chat.Guid, h.KV).ProviderSource.Should().BeNull();

        firstTurn.Complete();
        await firstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        h.Session.IsActive.Should().BeFalse();
        h.Errors.Should().BeEmpty();
        h.Chat.Messages.Last().Content.Should().Be("first answer");
        h.Chat.Messages.Last().GenerationState.Should().Be(MessageGenerationState.Completed);

        // 生成完成后继续添加消息并开始下一轮生成。
        h.AppendUserMessage("next");
        var secondTurn = h.Manager.Enqueue("second answer");
        var secondCompleted = h.WaitForCompletion();
        h.Service.StartGeneration(h.Session, h.Agent, h.Chat);
        await secondTurn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        secondTurn.Complete();
        await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        h.Session.IsActive.Should().BeFalse();
        h.Errors.Should().BeEmpty();
        h.Chat.Messages.Select(m => (m.sender, m.Content)).Should().Equal(
            (Sender.User, "hello"),
            (Sender.AI, "first answer"),
            (Sender.User, "next"),
            (Sender.AI, "second answer"));
        h.Chat.Messages.Should().OnlyContain(m => m.GenerationState == MessageGenerationState.Completed);
        h.Chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public async Task CancelThenReopenFromStorage_CanAppendMessageAndStartNextGeneration()
    {
        var h = CreateHarness();
        var firstTurn = h.Manager.Enqueue("final answer", partial: "partial answer");
        var firstCompleted = h.WaitForCompletion();

        h.Service.StartGeneration(h.Session, h.Agent, h.Chat);
        await firstTurn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 退出界面并在外部取消（例如另一个页面点击停止），当前页面实例已经销毁。
        await h.Service.StopGeneration(h.Chat.Guid.ToString());
        await firstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Session.IsActive.Should().BeFalse();

        // 重新进入页面时没有活跃会话，会通过 LoadAndMigrate + LoadAllMessages 重新打开。
        h.Service.CleanupSession(h.Chat.Guid.ToString());
        var reopened = Chat.LoadAndMigrate(h.Chat.Guid, h.KV, h.Store);
        reopened.LoadAllMessages(h.Store);

        reopened.Messages.Select(m => (m.sender, m.Content)).Should().Equal(
            (Sender.User, "hello"),
            (Sender.AI, "partial answer"));
        reopened.Messages.Last().GenerationState.Should().Be(MessageGenerationState.Completed);

        var newSession = h.Service.GetOrCreateSession(h.Chat.Guid.ToString(), h.Agent.Guid.ToString());
        newSession.Should().NotBeSameAs(h.Session);
        newSession.ErrorOccurred += (message, _) => h.Errors.Enqueue(message);
        var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        newSession.GenerationCompleted += () => secondCompleted.TrySetResult();

        var nextUser = new Message { sender = Sender.User, timestamp = DateTime.Now, Content = "next" };
        reopened.AddMessage(nextUser);
        reopened.SaveMessage(h.Store, nextUser);

        var secondTurn = h.Manager.Enqueue("second answer");
        h.Service.StartGeneration(newSession, h.Agent, reopened);
        await secondTurn.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        secondTurn.Complete();
        await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        newSession.IsActive.Should().BeFalse();
        h.Errors.Should().BeEmpty();
        reopened.Messages.Select(m => (m.sender, m.Content)).Should().Equal(
            (Sender.User, "hello"),
            (Sender.AI, "partial answer"),
            (Sender.User, "next"),
            (Sender.AI, "second answer"));
        reopened.Messages.Should().OnlyContain(m => m.GenerationState == MessageGenerationState.Completed);
        reopened.ValidateTree().Should().BeNull();
    }
}
