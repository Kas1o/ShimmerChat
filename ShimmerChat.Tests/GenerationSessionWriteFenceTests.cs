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
/// 旧生成在取消超时后仍然活着时，不得再用旧 Chat 快照写树；
/// 新生成开始后会推进写代际，旧任务必须收到 ChatWriteConflictException 而不是覆盖新分支。
/// </summary>
public class GenerationSessionWriteFenceTests
{
    private sealed class FakeKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _values = new();

        public string? Read(string spaceId, string key)
            => _values.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _values[(spaceId, key)] = value;
    }

    private sealed class ControlledManager : IGenerationManagerV2
    {
        private readonly TaskCompletionSource _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task FirstEntered => _firstEntered.Task;
        public Task FirstFinished => _firstFinished.Task;
        public bool StaleWriteBlocked { get; private set; }
        public bool StaleWriteSucceeded { get; private set; }

        public async Task GenerateStreamAsync(
            Agent agent, Chat chat,
            Func<ResponseEx, Task> onStreamDelta,
            Func<ResponseEx, Task> onAssistantComplete,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted = null,
            Func<Task>? onPostGenerationStarted = null,
            PipelineTreeOverrides? overrides = null,
            CancellationToken cancellationToken = default)
            => await Run(chat, onStreamDelta, onAssistantComplete);

        public Task GenerateStreamAsync(
            Agent agent, Chat chat,
            Func<ResponseEx, Task> onStreamDelta,
            Func<ResponseEx, Task> onAssistantComplete,
            Func<IReadOnlyList<Message>, Task>? onMessagesCommitted,
            Func<Task>? onPostGenerationStarted,
            GenerationInvocation invocation,
            PipelineTreeOverrides? overrides = null,
            CancellationToken cancellationToken = default)
            => Run(chat, onStreamDelta, onAssistantComplete);

        private async Task Run(Chat chat, Func<ResponseEx, Task> onDelta, Func<ResponseEx, Task> onComplete)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _firstEntered.TrySetResult();
                await _releaseFirst.Task; // 故意忽略取消令牌：模拟不响应取消的旧工具/脚本。
                try
                {
                    chat.AddMessage(new Message
                    {
                        sender = Sender.AI,
                        timestamp = DateTime.UtcNow,
                        Content = "stale-old-generation"
                    });
                    StaleWriteSucceeded = true;
                }
                catch (ChatWriteConflictException)
                {
                    StaleWriteBlocked = true;
                }

                _firstFinished.TrySetResult();
                return;
            }

            await onDelta(Response("new-generation", ""));
            await onComplete(Response("new-generation", ""));
        }

        private static ResponseEx Response(string content, string thinking) => new()
        {
            Body = new ChatMessage { Content = content, thinking = thinking },
            FinishReason = FinishReason.None
        };

        public void Release() => _releaseFirst.TrySetResult();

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

    [Fact]
    public async Task StaleGeneration_AfterCancelTimeout_IsBlockedFromWritingWhenNextGenerationStarts()
    {
        var chat = new Chat { Name = "fenced" };
        chat.AddMessage(new Message { sender = Sender.User, timestamp = DateTime.UtcNow, Content = "root" });

        var kv = new FakeKV();
        var agent = Agent.Create("agent", "");
        agent.Save(kv);
        var manager = new ControlledManager();
        var service = new GenerationSessionService(
            manager, new Mock<IMessageStoreService>().Object, kv, Mock.Of<ILocService>(),
            Mock.Of<IToolInteractionService>(), Mock.Of<ILogger<GenerationSessionService>>());

        var session = service.GetOrCreateSession(chat.Guid.ToString(), agent.Guid.ToString());
        service.StartGeneration(session, agent, chat);
        await manager.FirstEntered.WaitAsync(TimeSpan.FromSeconds(5));

        // 旧任务不响应取消：StopGeneration 等待 2 秒后超时返回，但任务仍然活着。
        await service.StopGeneration(chat.Guid.ToString());
        session.IsActive.Should().BeFalse();

        // 新生成在同一个会话/同一个 Chat 对象上开始，领取新的写代际。
        var newGenerationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GenerationCompleted += () => newGenerationFinished.TrySetResult();
        service.StartGeneration(session, agent, chat);
        await newGenerationFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.IsActive.Should().BeFalse();

        manager.Release();
        await manager.FirstFinished.WaitAsync(TimeSpan.FromSeconds(5));

        manager.StaleWriteBlocked.Should().BeTrue("旧生成必须被写代际拦截");
        manager.StaleWriteSucceeded.Should().BeFalse();
        chat.Messages.Select(m => m.Content).Should().Equal("root", "new-generation");
        chat.ValidateTree().Should().BeNull();
    }
}
