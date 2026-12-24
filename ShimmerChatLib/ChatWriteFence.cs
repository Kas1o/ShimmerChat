using System.Collections.Concurrent;

namespace ShimmerChatLib
{
    /// <summary>
    /// 旧 Chat 快照 / 旧生成试图继续写消息树时抛出。调用方必须把它当成真实失败，
    /// 不能吞成工具错误或自动忽略——否则丢失更新会重新变成静默的树损坏。
    /// </summary>
    public sealed class ChatWriteConflictException : InvalidOperationException
    {
        public ChatWriteConflictException(Guid chatGuid, string message) : base(message)
        {
            ChatGuid = chatGuid;
        }

        public Guid ChatGuid { get; }
    }

    /// <summary>
    /// 一次 Chat 写权限声明。每次重新加载 Chat 或开始新一轮生成都会领取新的代际，
    /// 旧代际的写操作会被拒绝。
    /// </summary>
    public sealed class ChatWriteLease
    {
        internal ChatWriteLease(Guid chatGuid, long epoch)
        {
            ChatGuid = chatGuid;
            Epoch = epoch;
        }

        public Guid ChatGuid { get; }
        public long Epoch { get; }

        public bool IsCurrent => ChatWriteCoordinator.IsCurrent(this);
    }

    /// <summary>
    /// 进程内的 Chat 写代际（fencing）协调器。
    /// <para>
    /// 背景：取消一个不响应令牌的生成后，旧任务可能继续持有旧 <see cref="Chat"/> 快照；
    /// 页面重新加载或重新生成时又会出现另一份快照。两份快照都能用 <see cref="Chat.SaveMessage"/>
    /// 把“自己看到的”父节点写回去，后写者会把先写者刚添加的分支从 Children 覆盖掉。
    /// 旧任务本身无法被线程中止，因此必须在写入口按代际拒绝它，而不是在任务超时后假装它已结束。
    /// </para>
    /// <para>
    /// 每次 <see cref="Chat.LoadAllMessages"/> / <see cref="Chat.LoadAndMigrate"/>、
    /// 页面/服务显式调用 <see cref="Chat.ClaimWriteLease"/>、以及每轮生成启动时都会推进代际。
    /// 旧 Chat 实例或旧生成作用域（见 <see cref="Enter"/>）的写入一律显式失败。
    /// 只读的 <see cref="Chat.Load"/>（列表、摘要、来源检查等）不推进代际，不会撤销活跃生成的写所有权。
    /// </para>
    /// <para>
    /// 状态只存在于当前进程：重启后旧任务也随之消失，不需要持久化代际。
    /// 该保护约束所有通过 <see cref="Chat"/> 公开写入口发生的修改；绕过 Chat 直写
    /// <see cref="Interface.IMessageStoreService"/> 的情况（例如全权限 CodeAct 脚本中故意这么做）
    /// 不在保护范围内。
    /// </para>
    /// </summary>
    public static class ChatWriteCoordinator
    {
        private static readonly ConcurrentDictionary<Guid, long> LatestEpochs = new();
        private static readonly AsyncLocal<AmbientScope?> Ambient = new();

        public static ChatWriteLease Claim(Guid chatGuid)
        {
            if (chatGuid == Guid.Empty)
                throw new ArgumentException("Chat GUID must not be empty.", nameof(chatGuid));

            long epoch = LatestEpochs.AddOrUpdate(
                chatGuid,
                1,
                static (_, previous) => checked(previous + 1));
            return new ChatWriteLease(chatGuid, epoch);
        }

        public static bool IsCurrent(ChatWriteLease lease)
        {
            ArgumentNullException.ThrowIfNull(lease);
            return LatestEpochs.TryGetValue(lease.ChatGuid, out var latest) && latest == lease.Epoch;
        }

        public static bool IsCurrent(Guid chatGuid, long epoch)
            => LatestEpochs.TryGetValue(chatGuid, out var latest) && latest == epoch;

        /// <summary>
        /// 在存储边界再检查一次当前异步流的写代际。生成任务绕开 Chat 直接调用
        /// <see cref="Interface.IMessageStoreService"/> 时，旧代际同样不能改消息记录。
        /// 非生成调用（没有异步流租约）保持原有行为。
        /// </summary>
        public static void ThrowIfStaleAmbient(Guid chatGuid, string operation)
        {
            if (!TryGetAmbient(chatGuid, out var lease) || lease.IsCurrent)
                return;

            throw new ChatWriteConflictException(chatGuid,
                $"Chat '{chatGuid}' {operation} rejected: this generation (lease {lease.Epoch}) is stale; " +
                "a newer generation or reloaded Chat has taken ownership.");
        }

        internal static bool HasClaim(Guid chatGuid)
            => LatestEpochs.ContainsKey(chatGuid);

        /// <summary>
        /// 把租约放进当前异步流。生成任务用它在整个生成生命周期内声明自己属于哪一代；
        /// 后代异步 continuation 会继承该值，旧代际不会因为 Chat 对象上后来设置了新租约而“自动续命”。
        /// </summary>
        public static IDisposable Enter(ChatWriteLease lease)
        {
            ArgumentNullException.ThrowIfNull(lease);
            var previous = Ambient.Value;
            Ambient.Value = new AmbientScope(lease, previous);
            return new AmbientScopeHandle(previous);
        }

        internal static bool TryGetAmbient(Guid chatGuid, out ChatWriteLease lease)
        {
            for (var scope = Ambient.Value; scope != null; scope = scope.Parent)
            {
                if (scope.Lease.ChatGuid == chatGuid)
                {
                    lease = scope.Lease;
                    return true;
                }
            }

            lease = null!;
            return false;
        }

        private sealed record AmbientScope(ChatWriteLease Lease, AmbientScope? Parent);

        private sealed class AmbientScopeHandle : IDisposable
        {
            private readonly AmbientScope? _previous;
            private bool _disposed;

            public AmbientScopeHandle(AmbientScope? previous) => _previous = previous;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                Ambient.Value = _previous;
            }
        }
    }
}
