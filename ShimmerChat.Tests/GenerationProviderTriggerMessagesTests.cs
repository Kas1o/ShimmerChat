using Microsoft.Extensions.Logging;
using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChat.Singletons;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 生成提供器触发入口：宿主只接收"初始消息列表"并落库，
/// 触发消息的数量、内容与角色完全由提供器决定。
/// </summary>
public class GenerationProviderTriggerMessagesTests
{
    private sealed class FakeKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _values = new();

        public string? Read(string spaceId, string key)
            => _values.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _values[(spaceId, key)] = value;
    }

    private sealed class FakeMessageStore : IMessageStoreService
    {
        private readonly Dictionary<Guid, List<Message>> _messages = new();

        public void InsertMessage(Guid chatGuid, Message message)
        {
            if (!_messages.TryGetValue(chatGuid, out var list))
                _messages[chatGuid] = list = new List<Message>();
            list.Add(message);
        }

        public void UpdateMessage(Guid chatGuid, Message message)
        {
            var list = _messages[chatGuid];
            var index = list.FindIndex(m => m.Id == message.Id);
            if (index >= 0) list[index] = message;
        }

        public void DeleteMessage(Guid chatGuid, Message message)
        {
            if (_messages.TryGetValue(chatGuid, out var list))
                list.RemoveAll(m => m.Id == message.Id);
        }

        public Message? GetMessage(Guid chatGuid, Guid messageGuid)
            => _messages.TryGetValue(chatGuid, out var list)
                ? list.FirstOrDefault(m => m.Id == messageGuid)
                : null;

        public List<Message> GetMessages(Guid chatGuid, int skip, int take)
            => _messages.TryGetValue(chatGuid, out var list)
                ? list.Skip(skip).Take(take).ToList()
                : new List<Message>();

        public int GetMessageCount(Guid chatGuid)
            => _messages.TryGetValue(chatGuid, out var list) ? list.Count : 0;

        public void DeleteAllMessages(Guid chatGuid) => _messages.Remove(chatGuid);

        public string? GetLastMessagePreview(Guid chatGuid)
            => _messages.TryGetValue(chatGuid, out var list) && list.Count > 0
                ? list[^1].CurrentVersion?.Content
                : null;

        public IEnumerable<Guid> GetAllChatGuids() => _messages.Keys;
    }

    private sealed class FakeEventStore : IGenerationEventStore
    {
        private readonly Dictionary<Guid, List<GenerationEvent>> _events = new();

        public List<GenerationEvent> GetEvents(Guid agentGuid)
            => _events.TryGetValue(agentGuid, out var list) ? list : new List<GenerationEvent>();

        public GenerationEvent? GetEvent(Guid agentGuid, string eventId)
            => GetEvents(agentGuid).FirstOrDefault(e => e.Id == eventId);

        public void SaveEvents(Guid agentGuid, List<GenerationEvent> events)
            => _events[agentGuid] = events;

        public void UpdateEvent(Guid agentGuid, GenerationEvent evt)
        {
            var list = GetEvents(agentGuid);
            var index = list.FindIndex(e => e.Id == evt.Id);
            if (index >= 0) list[index] = evt;
            else list.Add(evt);
            _events[agentGuid] = list;
        }

        public void UpdateEventStatus(Guid agentGuid, string eventId,
            DateTime? lastTriggerTime, string? lastRunStatus)
        {
        }
    }

    private sealed class FakeRegistry(params Type[] types) : IGenerationProviderRegistry
    {
        private readonly Dictionary<string, ProviderTypeInfo> _infos = types.ToDictionary(
            t => t.FullName!,
            t => new ProviderTypeInfo(t.FullName!, t, "test.provider", null, "T"));

        public IReadOnlyList<ProviderTypeInfo> GetAllProviderTypes() => _infos.Values.ToList();

        public ProviderTypeInfo? GetProviderType(string typeName)
            => _infos.TryGetValue(typeName, out var info) ? info : null;

        public IGenerationProvider? CreateInstance(ProviderTypeInfo typeInfo)
            => Activator.CreateInstance(typeInfo.Type) as IGenerationProvider;
    }

    /// <summary>支持手动触发：手动消息固定为两条、不同角色，用于验证宿主不假设数量。</summary>
    private sealed class ManualTestProvider : IGenerationProvider, IManualTriggerProvider
    {
        [NodeProperty("test.manual_text")]
        public string ManualText { get; set; } = "manual";

        public Task StartAsync(ProviderRuntimeContext runtime, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public IReadOnlyList<Message> CreateManualTriggerMessages() =>
        [
            NewMessage(Sender.User, ManualText),
            NewMessage(Sender.System, "policy")
        ];
    }

    /// <summary>只支持后台调度，不实现手动触发能力。</summary>
    private sealed class ScheduledOnlyProvider : IGenerationProvider
    {
        public Task StartAsync(ProviderRuntimeContext runtime, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>违约实现：接口约定返回非 null，但坏插件可能返回 null。</summary>
    private sealed class NullManualProvider : IGenerationProvider, IManualTriggerProvider
    {
        public Task StartAsync(ProviderRuntimeContext runtime, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public IReadOnlyList<Message> CreateManualTriggerMessages() => null!;
    }

    private static Message NewMessage(string sender, string content, long order = -1) => new()
    {
        sender = sender,
        timestamp = DateTime.Now,
        Order = order,
        message = new ChatMessage { Content = content }
    };

    private static GenerationProviderHostService CreateHost(
        FakeKV kv, FakeMessageStore messageStore, FakeEventStore eventStore,
        Mock<IGenerationManagerV2> manager, params Type[] providerTypes)
    {
        var sessionService = new GenerationSessionService(
            manager.Object,
            messageStore,
            kv,
            Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(),
            Mock.Of<ILogger<GenerationSessionService>>());

        return new GenerationProviderHostService(
            new FakeRegistry(providerTypes),
            eventStore,
            kv,
            messageStore,
            sessionService,
            Mock.Of<IDebugOutputService>(),
            Mock.Of<ILocService>(),
            Mock.Of<ILogger<GenerationProviderHostService>>());
    }

    private static Mock<IGenerationManagerV2> CreateManager()
    {
        var manager = new Mock<IGenerationManagerV2>();
        manager.Setup(m => m.GenerateStreamAsync(
                It.IsAny<Agent>(),
                It.IsAny<Chat>(),
                It.IsAny<Func<ResponseEx, Task>>(),
                It.IsAny<Func<ResponseEx, Task>>(),
                It.IsAny<Func<IReadOnlyList<Message>, Task>>(),
                It.IsAny<Func<Task>>(),
                It.IsAny<GenerationInvocation>(),
                It.IsAny<PipelineTreeOverrides>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return manager;
    }

    private static (Agent Agent, GenerationEvent Event) Seed(
        FakeKV kv, Type providerType, string? configJson = null)
    {
        var agent = Agent.Create("agent", "");
        agent.Save(kv);

        var evt = new GenerationEvent
        {
            ProviderTypeName = providerType.FullName!,
            Name = "event",
            ConfigJson = configJson
        };
        return (agent, evt);
    }

    [Fact]
    public async Task TriggerAsync_WritesAllInitialMessagesInOrder_AndAssignsOrder()
    {
        var kv = new FakeKV();
        var messageStore = new FakeMessageStore();
        var eventStore = new FakeEventStore();
        var (agent, evt) = Seed(kv, typeof(ManualTestProvider));
        eventStore.SaveEvents(agent.Guid, [evt]);
        var host = CreateHost(kv, messageStore, eventStore, CreateManager(), typeof(ManualTestProvider));

        var initialMessages = new List<Message>
        {
            NewMessage(Sender.User, "first", order: 42),
            NewMessage(Sender.System, "second"),
            NewMessage(Sender.AI, "third")
        };

        var chatGuid = await host.TriggerAsync(agent.Guid, evt.Id, initialMessages);

        var stored = messageStore.GetMessages(chatGuid, 0, 10);
        stored.Select(m => m.sender).Should().Equal(Sender.User, Sender.System, Sender.AI);
        stored.Select(m => m.CurrentVersion!.Content).Should().Equal("first", "second", "third");
        // Order 由 Chat 契约统一分配，提供器传入的值不被信任
        stored.Select(m => m.Order).Should().Equal(0L, 1L, 2L);
    }

    [Fact]
    public async Task TriggerAsync_WithEmptyMessages_RunsWithoutInitialMessages()
    {
        var kv = new FakeKV();
        var messageStore = new FakeMessageStore();
        var eventStore = new FakeEventStore();
        var (agent, evt) = Seed(kv, typeof(ScheduledOnlyProvider));
        eventStore.SaveEvents(agent.Guid, [evt]);
        var host = CreateHost(kv, messageStore, eventStore, CreateManager(), typeof(ScheduledOnlyProvider));

        var chatGuid = await host.TriggerAsync(agent.Guid, evt.Id, Array.Empty<Message>());

        messageStore.GetMessages(chatGuid, 0, 10).Should().BeEmpty();
    }

    [Fact]
    public async Task TriggerAsync_WithNullMessages_FailsExplicitly()
    {
        var kv = new FakeKV();
        var messageStore = new FakeMessageStore();
        var eventStore = new FakeEventStore();
        var (agent, evt) = Seed(kv, typeof(ScheduledOnlyProvider));
        eventStore.SaveEvents(agent.Guid, [evt]);
        var host = CreateHost(kv, messageStore, eventStore, CreateManager(), typeof(ScheduledOnlyProvider));

        var act = () => host.TriggerAsync(agent.Guid, evt.Id, null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
        messageStore.GetAllChatGuids().Should().BeEmpty();
    }

    [Fact]
    public async Task TriggerManualAsync_UsesProviderConstructedMessages()
    {
        var kv = new FakeKV();
        var messageStore = new FakeMessageStore();
        var eventStore = new FakeEventStore();
        var (agent, evt) = Seed(kv, typeof(ManualTestProvider), """{"ManualText":"hello"}""");
        eventStore.SaveEvents(agent.Guid, [evt]);
        var host = CreateHost(kv, messageStore, eventStore, CreateManager(), typeof(ManualTestProvider));

        var chatGuid = await host.TriggerManualAsync(agent.Guid, evt.Id);

        var stored = messageStore.GetMessages(chatGuid, 0, 10);
        stored.Select(m => m.sender).Should().Equal(Sender.User, Sender.System);
        stored.Select(m => m.CurrentVersion!.Content).Should().Equal("hello", "policy");
    }

    [Fact]
    public async Task TriggerManualAsync_OnProviderWithoutCapability_FailsAndWritesNoChat()
    {
        var kv = new FakeKV();
        var messageStore = new FakeMessageStore();
        var eventStore = new FakeEventStore();
        var (agent, evt) = Seed(kv, typeof(ScheduledOnlyProvider));
        eventStore.SaveEvents(agent.Guid, [evt]);
        var host = CreateHost(kv, messageStore, eventStore, CreateManager(), typeof(ScheduledOnlyProvider));

        var act = () => host.TriggerManualAsync(agent.Guid, evt.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
        messageStore.GetAllChatGuids().Should().BeEmpty();
    }

    [Fact]
    public void SupportsManualTrigger_ReflectsProviderCapability()
    {
        var host = CreateHost(new FakeKV(), new FakeMessageStore(), new FakeEventStore(),
            CreateManager(), typeof(ManualTestProvider), typeof(ScheduledOnlyProvider));

        host.SupportsManualTrigger(typeof(ManualTestProvider).FullName!).Should().BeTrue();
        host.SupportsManualTrigger(typeof(ScheduledOnlyProvider).FullName!).Should().BeFalse();
        host.SupportsManualTrigger("Missing.Type").Should().BeFalse();
    }

    [Fact]
    public async Task TriggerManualAsync_WhenProviderReturnsNull_FailsExplicitly()
    {
        var kv = new FakeKV();
        var messageStore = new FakeMessageStore();
        var eventStore = new FakeEventStore();
        var (agent, evt) = Seed(kv, typeof(NullManualProvider));
        eventStore.SaveEvents(agent.Guid, [evt]);
        var host = CreateHost(kv, messageStore, eventStore, CreateManager(),
            typeof(NullManualProvider));

        var act = () => host.TriggerManualAsync(agent.Guid, evt.Id);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*returned null*");
        messageStore.GetAllChatGuids().Should().BeEmpty();
    }
}
