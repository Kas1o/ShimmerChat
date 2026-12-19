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
/// 生成会话对「当前生成目标」的追踪：流式增量落在哪个区域，动画就跟随哪个区域。
/// </summary>
public class GenerationSessionTargetTests
{
    private sealed class FakeKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _values = new();

        public string? Read(string spaceId, string key)
            => _values.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _values[(spaceId, key)] = value;
    }

    private sealed class ScriptedGenerationManager : IGenerationManagerV2
    {
        private readonly Func<Chat, Func<ResponseEx, Task>, Func<ResponseEx, Task>, Func<Task>?, Task> _script;

        public ScriptedGenerationManager(
            Func<Chat, Func<ResponseEx, Task>, Func<ResponseEx, Task>, Func<Task>?, Task> script)
            => _script = script;

        public Task GenerateStreamAsync(
            Agent agent, Chat chat,
            Func<ResponseEx, Task> onStreamDelta,
            Func<ResponseEx, Task> onAssistantComplete,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted = null,
            Func<Task>? onPostGenerationStarted = null,
            PipelineTreeOverrides? overrides = null,
            CancellationToken cancellationToken = default)
            => _script(chat, onStreamDelta, onAssistantComplete, onPostGenerationStarted);

        public Task GenerateStreamAsync(
            Agent agent, Chat chat,
            Func<ResponseEx, Task> onStreamDelta,
            Func<ResponseEx, Task> onAssistantComplete,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted,
            Func<Task>? onPostGenerationStarted,
            GenerationInvocation invocation,
            PipelineTreeOverrides? overrides = null,
            CancellationToken cancellationToken = default)
            => _script(chat, onStreamDelta, onAssistantComplete, onPostGenerationStarted);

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

    private static ResponseEx Response(
        string content, string? thinking, List<ToolCall>? toolCalls = null,
        Dictionary<string, object>? metadata = null)
        => new()
        {
            Body = new ChatMessage
            {
                Content = content,
                thinking = thinking,
                toolCalls = toolCalls,
                GenerationMetadata = metadata
            },
            FinishReason = FinishReason.None
        };

    private static string Snapshot(Chat chat)
    {
        var message = chat.Messages.Last();
        return $"{message.GenerationState}:{message.GenerationTarget}";
    }

    [Fact]
    public async Task StreamDeltas_MoveGenerationTargetWithTheLastChangedArea()
    {
        var chat = new Chat { Name = "targets" };
        var kv = new FakeKV();
        var agent = Agent.Create("agent", "");
        agent.Save(kv);
        var store = new Mock<IMessageStoreService>();
        var observed = new List<string>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var manager = new ScriptedGenerationManager(async (targetChat, onDelta, onComplete, onPost) =>
        {
            // 首轮：先思考，再有正文，最后出现工具调用
            await onDelta(Response("", "第一步思考"));
            observed.Add(Snapshot(targetChat));

            await onDelta(Response("正文开始", "第一步思考"));
            observed.Add(Snapshot(targetChat));

            await onDelta(Response("正文开始", "第一步思考",
            [
                new ToolCall { name = "read_file", id = "c1", arguments = "{\"path\":", index = 0 }
            ]));
            observed.Add(Snapshot(targetChat));

            // 仅元数据变化 / 参数未变：目标保持
            await onDelta(Response("正文开始", "第一步思考",
            [
                new ToolCall { name = "read_file", id = "c1", arguments = "{\"path\":", index = 0 }
            ], metadata: new Dictionary<string, object> { ["finish"] = "none" }));
            observed.Add(Snapshot(targetChat));

            // 工具参数继续累积：目标仍为工具调用
            await onDelta(Response("正文开始", "第一步思考",
            [
                new ToolCall { name = "read_file", id = "c1", arguments = "{\"path\":\"a.txt\"}", index = 0 }
            ]));
            observed.Add(Snapshot(targetChat));

            // 再次只更新思维链：目标切回思维链
            await onDelta(Response("正文开始", "补充思考",
            [
                new ToolCall { name = "read_file", id = "c1", arguments = "{\"path\":\"a.txt\"}", index = 0 }
            ]));
            observed.Add(Snapshot(targetChat));

            // 进入后处理：目标清空
            if (onPost != null)
                await onPost();
            observed.Add(Snapshot(targetChat));

            await onComplete(Response("正文开始", "补充思考",
            [
                new ToolCall { name = "read_file", id = "c1", arguments = "{\"path\":\"a.txt\"}", index = 0 }
            ]));
            observed.Add(Snapshot(targetChat));
        });

        var service = new GenerationSessionService(
            manager, store.Object, kv, Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(), Mock.Of<ILogger<GenerationSessionService>>());

        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        session.GenerationCompleted += () => finished.TrySetResult();

        service.StartGeneration(session, agent, chat);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        observed.Should().Equal(
            "Generating:Thinking",
            "Generating:Content",
            "Generating:ToolCall",
            "Generating:ToolCall",
            "Generating:ToolCall",
            "Generating:Thinking",
            "PostProcessing:None",
            "Completed:None");
    }

    [Fact]
    public async Task StreamDeltas_EmptyToolCallListDoesNotLookLikeAToolCallUpdate()
    {
        var chat = new Chat { Name = "empty-tools" };
        var kv = new FakeKV();
        var agent = Agent.Create("agent", "");
        agent.Save(kv);
        var observed = new List<string>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var manager = new ScriptedGenerationManager(async (targetChat, onDelta, onComplete, onPost) =>
        {
            // 流式解析器即使没有工具调用也会携带空列表，不能因此把目标误判为工具调用
            await onDelta(Response("", "思考", []));
            observed.Add(Snapshot(targetChat));

            await onDelta(Response("正文", "思考", []));
            observed.Add(Snapshot(targetChat));

            await onComplete(Response("正文", "思考", []));
            observed.Add(Snapshot(targetChat));
        });

        var service = new GenerationSessionService(
            manager, new Mock<IMessageStoreService>().Object, kv, Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(), Mock.Of<ILogger<GenerationSessionService>>());

        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        session.GenerationCompleted += () => finished.TrySetResult();

        service.StartGeneration(session, agent, chat);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        observed.Should().Equal(
            "Generating:Thinking",
            "Generating:Content",
            "Completed:None");
    }

    [Fact]
    public async Task StreamDeltas_EmptyThinkingStringDoesNotLookLikeAThinkingUpdate()
    {
        var chat = new Chat { Name = "empty-thinking" };
        var kv = new FakeKV();
        var agent = Agent.Create("agent", "");
        agent.Save(kv);
        var observed = new List<string>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var manager = new ScriptedGenerationManager(async (targetChat, onDelta, onComplete, onPost) =>
        {
            // 首个空增量（内容 / 思考 / 工具调用都为空）不应让界面误以为正在更新某个目标
            await onDelta(Response("", "", []));
            observed.Add(Snapshot(targetChat));

            await onDelta(Response("正文", "", []));
            observed.Add(Snapshot(targetChat));

            await onComplete(Response("正文", "", []));
            observed.Add(Snapshot(targetChat));
        });

        var service = new GenerationSessionService(
            manager, new Mock<IMessageStoreService>().Object, kv, Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(), Mock.Of<ILogger<GenerationSessionService>>());

        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        session.GenerationCompleted += () => finished.TrySetResult();

        service.StartGeneration(session, agent, chat);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        observed.Should().Equal(
            "Generating:None",
            "Generating:Content",
            "Completed:None");
    }

    [Fact]
    public async Task RegenerateTarget_FillsTheNewSiblingBranch_AndKeepsOldBranchSubtree()
    {
        var chat = new Chat { Name = "branch-target" };
        var kv = new FakeKV();
        var agent = Agent.Create("agent", "");
        agent.Save(kv);
        var user = new Message { sender = Sender.User, timestamp = DateTime.Now, Content = "question" };
        var oldAi = new Message { sender = Sender.AI, timestamp = DateTime.Now, Content = "old answer" };
        var oldFollowUp = new Message { sender = Sender.User, timestamp = DateTime.Now, Content = "old follow-up" };
        chat.AddMessage(user);
        chat.AddMessage(oldAi);
        chat.AddMessage(oldFollowUp);

        var branch = new Message
        {
            sender = Sender.AI,
            timestamp = DateTime.Now,
            GenerationState = MessageGenerationState.Regenerating
        };
        chat.AddBranch(oldAi, branch);
        chat.Messages.Should().Equal(user, branch);

        var service = CreateService(kv, (targetChat, onDelta, onComplete, _) =>
        {
            user.Children.Should().Equal(oldAi.Id, branch.Id);
            oldAi.Children.Should().Equal(oldFollowUp.Id);
            chat.FindMessage(branch.Id).Should().BeSameAs(branch);
            return CompleteAsync(targetChat, onDelta, onComplete, "new answer");
        });

        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GenerationCompleted += () => finished.SetResult();

        service.StartGeneration(session, agent, chat, targetMessage: branch);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        branch.Content.Should().Be("new answer");
        branch.GenerationState.Should().Be(MessageGenerationState.Completed);
        chat.Messages.Should().Equal(user, branch);
        oldAi.Content.Should().Be("old answer");
        oldAi.Children.Should().Equal(oldFollowUp.Id);
        oldFollowUp.Content.Should().Be("old follow-up");
        chat.ValidateTree().Should().BeNull();
    }

    [Fact]
    public async Task FailedGeneration_KeepsTheEmptyBranchNode()
    {
        var chat = new Chat { Name = "branch-failure" };
        var kv = new FakeKV();
        var agent = Agent.Create("agent", "");
        agent.Save(kv);
        var user = new Message { sender = Sender.User, timestamp = DateTime.Now, Content = "question" };
        var oldAi = new Message { sender = Sender.AI, timestamp = DateTime.Now, Content = "old answer" };
        chat.AddMessage(user);
        chat.AddMessage(oldAi);
        var branch = new Message
        {
            sender = Sender.AI,
            timestamp = DateTime.Now,
            Content = "",
            GenerationState = MessageGenerationState.Regenerating
        };
        chat.AddBranch(oldAi, branch);

        var service = CreateService(kv, (_, _, _, _) =>
            throw new InvalidOperationException("provider failed"));
        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        var errors = new List<string>();
        service.GetSession(chat.Guid.ToString())!.ErrorOccurred += (message, _) => errors.Add(message);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GenerationCompleted += () => finished.SetResult();

        service.StartGeneration(session, agent, chat, targetMessage: branch);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        errors.Should().Contain(message => message.Contains("provider failed"));
        branch.Content.Should().BeEmpty();
        branch.GenerationState.Should().Be(MessageGenerationState.Completed);
        chat.Messages.Should().Equal(user, branch);
        oldAi.Content.Should().Be("old answer");
        chat.ValidateTree().Should().BeNull();
    }

    private static GenerationSessionService CreateService(
        FakeKV kv,
        Func<Chat, Func<ResponseEx, Task>, Func<ResponseEx, Task>, Func<Task>?, Task> script)
    {
        return new GenerationSessionService(
            new ScriptedGenerationManager(script),
            new Mock<IMessageStoreService>().Object,
            kv,
            Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(),
            Mock.Of<ILogger<GenerationSessionService>>());
    }

    private static async Task CompleteAsync(
        Chat chat,
        Func<ResponseEx, Task> onDelta,
        Func<ResponseEx, Task> onComplete,
        string content)
    {
        await onDelta(Response(content, ""));
        await onComplete(Response(content, ""));
    }
}
