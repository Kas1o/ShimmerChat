using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using SharperLLM.API;
using ShimmerChatLib.Interface;
using ShimmerChatLib.ChatView;
using SharperLLM.Util;

namespace ShimmerChatLib
{
    /// <summary>
    /// 对话树。每个 Message 节点拥有完整消息状态；节点的有序子节点表示同一位置的不同分支。
    /// 根节点保存在 <see cref="RootMessageIds"/>，每个父节点通过 <see cref="Message.ActiveChildId"/>
    /// 记住自己选中的分支；<see cref="Messages"/> 是当前从根到叶的活动路径视图。
    /// </summary>
    public class Chat
    {
        private static ILogger<Chat>? _logger;

        static Chat() { }

        internal static void SetLogger(ILogger<Chat> logger) => _logger = logger;

        public required string Name
        {
            get => field;
            set => field = value;
        }

        public Guid Guid { get; set; }

        /// <summary>当前活动路径（根到叶）。隐藏分支不在这个集合中，但仍在消息存储与 <see cref="AllMessages"/> 中。</summary>
        [JsonIgnore]
        public ObservableCollection<Message> Messages { get; set; }

        /// <summary>根位置的有序分支节点 Id。</summary>
        public List<Guid> RootMessageIds { get; set; } = new();

        /// <summary>根位置当前选中的分支节点 Id。</summary>
        public Guid? ActiveRootMessageId { get; set; }

        public DateTime CreateTime { get; set; }
        public DateTime LastModifyTime { get; set; }
        public string LastMessagePreview { get; set; } = string.Empty;
        public int MessageCount { get; set; }

        /// <summary>来源提供器类型名。null = 用户直接对话；非 null = 由生成提供器（CRON、Hook 等）创建的会话。</summary>
        public string? ProviderSource { get; set; }

        /// <summary>来源生成事件 Id（与 <see cref="ProviderSource"/> 配套）</summary>
        public string? SourceEventId { get; set; }

        /// <summary>
        /// 触发时由提供器盖印的渲染修改树覆盖 JSON（null = 继承 Agent）。
        /// 随 Chat 持久化，保证后续渲染始终使用生成时的树，不受事件配置后续修改影响。
        /// </summary>
        public string? SourceRenderModifierTreeJson { get; set; }

        [JsonIgnore]
        private Dictionary<Guid, Message> _allMessages = new();

        /// <summary>
        /// 本实例最近一次领取的写代际。重新加载、重新生成或显式 Claim 都会推进代际；
        /// 旧实例/旧生成代际的写入由 <see cref="EnsureWritable"/> 拒绝，避免旧快照覆盖新分支。
        /// </summary>
        [JsonIgnore]
        private long? _writeEpoch;

        /// <summary>整棵树中的所有节点（包括隐藏分支）。</summary>
        [JsonIgnore]
        public IReadOnlyCollection<Message> AllMessages => _allMessages.Values;

        [JsonIgnore]
        public int TotalMessageCount => _allMessages.Count;

        public Chat()
        {
            Messages = new ObservableCollection<Message>();
            Guid = Guid.NewGuid();
        }

        public void Save(IKVDataService kvDataService)
        {
            EnsureWritable();
            var chatJson = JsonConvert.SerializeObject(this);
            kvDataService.Write("Chats", Guid.ToString(), chatJson);
        }

        public static Chat Load(Guid guid, IKVDataService kvDataService)
        {
            var chatJson = kvDataService.Read("Chats", guid.ToString());
            if (chatJson == null)
            {
                throw new InvalidOperationException($"Chat with GUID '{guid}' not found.");
            }
            var chat = JsonConvert.DeserializeObject<Chat>(chatJson)
                ?? throw new InvalidOperationException($"Chat with GUID '{guid}' could not be deserialized.");
            chat.ResetRuntimeState();
            // 只读加载不领取写代际：对话列表、摘要和来源检查可能在生成中途读取同一份 Chat，
            // 不能让这些读取撤销正在运行生成的写所有权。需要写入的调用方必须显式 ClaimWriteLease。
            return chat;
        }

        public static Chat LoadAndMigrate(Guid guid, IKVDataService kvDataService, IMessageStoreService messageStore)
        {
            var chatJson = kvDataService.Read("Chats", guid.ToString());
            if (chatJson == null)
            {
                throw new InvalidOperationException($"Chat with GUID '{guid}' not found.");
            }

            var chat = JsonConvert.DeserializeObject<Chat>(chatJson)
                ?? throw new InvalidOperationException($"Chat with GUID '{guid}' could not be deserialized.");
            chat.ResetRuntimeState();
            // 打开并迁移会话即视为接管这份对话：必须在迁移写入前领取新代际，
            // 让旧页面/旧生成持有的 Chat 快照从此禁止写入。
            chat.ClaimWriteLease();

            int existingCount = messageStore.GetMessageCount(guid);
            if (existingCount == 0)
            {
                try
                {
                    var legacy = JsonConvert.DeserializeObject<LegacyChatData>(chatJson);
                    if (legacy?.Messages != null && legacy.Messages.Count > 0)
                    {
                        for (int i = 0; i < legacy.Messages.Count; i++)
                        {
                            var msg = legacy.Messages[i];
                            if (msg.Id == Guid.Empty) msg.Id = Guid.NewGuid();
                            if (msg.LegacyOrder < 0) msg.LegacyOrder = i;
                        }
                        chat.MigrateLegacyTree(messageStore, legacy.Messages, kvDataService);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("Legacy chat migration warning for chat {Guid}: {Message}", guid, ex.Message);
                    throw;
                }
            }
            else
            {
                chat.MessageCount = existingCount;
            }

            return chat;
        }

        private void ResetRuntimeState()
        {
            Messages = new ObservableCollection<Message>();
            _allMessages = new Dictionary<Guid, Message>();
            RootMessageIds ??= new List<Guid>();
        }

        /// <summary>
        /// 为当前实例领取新的写代际，并让此前所有代际失效。
        /// 页面加载 Chat 后调用它接管所有权；生成会话在每轮生成开始时也调用它隔离旧任务。
        /// 生成任务应把返回的租约放入 ChatWriteCoordinator.Enter 作用域，
        /// 这样即使之后同一个 Chat 对象又领取了新代际，旧任务仍会被识别为过期写入者。
        /// </summary>
        public ChatWriteLease ClaimWriteLease()
        {
            var lease = ChatWriteCoordinator.Claim(Guid);
            _writeEpoch = lease.Epoch;
            return lease;
        }

        /// <summary>
        /// 所有会改变消息树或持久化消息的入口都必须先调用这里。
        /// 优先级：当前异步流的生成租约 &gt; 本实例的写代际 &gt; 从未领取过代际的独立实例（测试/新建）。
        /// 一旦该 Chat 在任何地方被领取过代际，未持有当前代际的旧实例也不能再写。
        /// </summary>
        private void EnsureWritable()
        {
            if (ChatWriteCoordinator.TryGetAmbient(Guid, out var ambient))
            {
                if (!ambient.IsCurrent)
                    throw new ChatWriteConflictException(Guid,
                        $"Chat '{Guid}' write rejected: this generation (lease {ambient.Epoch}) is stale; " +
                        "a newer generation or reloaded Chat has taken ownership.");
                return;
            }

            if (_writeEpoch is long epoch)
            {
                if (!ChatWriteCoordinator.IsCurrent(Guid, epoch))
                    throw new ChatWriteConflictException(Guid,
                        $"Chat '{Guid}' write rejected: this Chat snapshot (lease {epoch}) is stale; " +
                        "a newer generation or reloaded Chat has taken ownership.");
                return;
            }

            if (ChatWriteCoordinator.HasClaim(Guid))
                throw new ChatWriteConflictException(Guid,
                    $"Chat '{Guid}' write rejected: this Chat snapshot has no current write lease; " +
                    "reload the chat or claim a lease before modifying it.");
        }

        private class LegacyChatData
        {
            public List<Message>? Messages { get; set; }
        }

        // ---- 活动路径与查找 ----

        public Message? FindMessage(Guid messageId)
            => _allMessages.TryGetValue(messageId, out var message) ? message : null;

        /// <summary>返回该消息所在分支组（同父兄弟，根消息则是根分支）中的全部消息。</summary>
        public IReadOnlyList<Message> GetSiblingMessages(Message message)
        {
            ArgumentNullException.ThrowIfNull(message);
            IReadOnlyList<Guid> ids;
            if (message.ParentId is Guid parentId)
            {
                if (!_allMessages.TryGetValue(parentId, out var parent))
                    return Array.Empty<Message>();
                ids = parent.Children;
            }
            else
            {
                ids = RootMessageIds;
            }

            var result = new List<Message>(ids.Count);
            foreach (var id in ids)
            {
                if (!_allMessages.TryGetValue(id, out var sibling))
                    throw new InvalidOperationException(
                        $"Message '{id}' listed as a sibling in chat '{Guid}' is missing.");
                result.Add(sibling);
            }
            return result;
        }

        public int GetSiblingIndex(Message message)
        {
            ArgumentNullException.ThrowIfNull(message);
            IReadOnlyList<Guid> ids;
            if (message.ParentId is Guid parentId)
            {
                if (!_allMessages.TryGetValue(parentId, out var parent))
                    return -1;
                ids = parent.Children;
            }
            else
            {
                ids = RootMessageIds;
            }
            for (int i = 0; i < ids.Count; i++)
                if (ids[i] == message.Id) return i;
            return -1;
        }

        /// <summary>选择指定消息作为其父节点/根位置的活动分支。</summary>
        public void SelectBranch(Message message, IMessageStoreService? messageStore = null)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(message);
            if (!_allMessages.ContainsKey(message.Id))
                throw new InvalidOperationException($"Message '{message.Id}' is not in chat '{Guid}'.");

            if (message.ParentId is Guid parentId)
            {
                if (!_allMessages.TryGetValue(parentId, out var parent))
                    throw new InvalidOperationException($"Parent message '{parentId}' is not in chat '{Guid}'.");
                if (!parent.Children.Contains(message.Id))
                    throw new InvalidOperationException($"Message '{message.Id}' is not a child of '{parentId}'.");
                if (parent.ActiveChildId != message.Id)
                {
                    parent.ActiveChildId = message.Id;
                    messageStore?.UpdateMessage(Guid, parent);
                }
            }
            else
            {
                if (!RootMessageIds.Contains(message.Id))
                    throw new InvalidOperationException($"Message '{message.Id}' is not a root branch of chat '{Guid}'.");
                ActiveRootMessageId = message.Id;
            }

            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        private void RebuildActivePath()
        {
            Messages.Clear();
            var nextId = ActiveRootMessageId ?? (RootMessageIds.Count > 0 ? RootMessageIds[0] : null);
            var visited = new HashSet<Guid>();
            while (nextId is Guid id)
            {
                if (!visited.Add(id))
                    throw new InvalidOperationException($"Cycle detected at message '{id}' in chat '{Guid}'.");
                if (!_allMessages.TryGetValue(id, out var node))
                    throw new InvalidOperationException($"Message '{id}' referenced by chat '{Guid}' is missing.");

                Messages.Add(node);
                if (node.Children.Count == 0)
                    break;

                var childId = node.ActiveChildId ?? node.Children[0];
                if (!node.Children.Contains(childId))
                    throw new InvalidOperationException(
                        $"Message '{node.Id}' selects child '{childId}' which is not in its children list.");
                nextId = childId;
            }
        }

        private void UpdateSummaryFromActivePath()
        {
            MessageCount = _allMessages.Count;
            var last = Messages.LastOrDefault();
            var content = last?.Content;
            LastMessagePreview = string.IsNullOrEmpty(content)
                ? string.Empty
                : content.Length > 50 ? content[..50] + "..." : content;
        }

        // ---- 树修改 ----

        public void AddMessage(Message message)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(message);
            if (_allMessages.Count > 0 && Messages.Count == 0)
                throw new InvalidOperationException(
                    $"Chat '{Guid}' has messages but no active path; repair the tree before appending.");
            EnsureNewNode(message);

            var parent = Messages.LastOrDefault();
            if (parent != null)
            {
                message.ParentId = parent.Id;
                parent.Children.Add(message.Id);
                parent.ActiveChildId = message.Id;
            }
            else
            {
                message.ParentId = null;
                RootMessageIds.Add(message.Id);
                ActiveRootMessageId = message.Id;
            }

            _allMessages[message.Id] = message;
            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        /// <summary>为指定消息创建同级分叉节点并选中；旧节点及其子树保持不变。</summary>
        public void AddBranch(Message source, Message branch)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(branch);
            if (!_allMessages.ContainsKey(source.Id))
                throw new InvalidOperationException($"Source message '{source.Id}' is not in chat '{Guid}'.");
            EnsureNewNode(branch);

            branch.ParentId = source.ParentId;
            if (source.ParentId is Guid parentId)
            {
                var parent = _allMessages[parentId];
                parent.Children.Add(branch.Id);
                parent.ActiveChildId = branch.Id;
            }
            else
            {
                RootMessageIds.Add(branch.Id);
                ActiveRootMessageId = branch.Id;
            }

            _allMessages[branch.Id] = branch;
            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        /// <summary>
        /// 以 <paramref name="source"/> 为模板创建一条应用编辑内容的新同级分支并选中，然后持久化新分支与父节点。
        /// 原节点及其子树保持不变；新分支是叶子节点（分支是替代关系，不继承后续消息），
        /// 除正文与思考外的消息状态（工具调用、图片附件、Metadata 等）从原节点完整复制。
        /// 持久化失败时回滚内存中的树修改并重新抛出异常，由调用方返回明确的失败结果。
        /// </summary>
        public Message AddEditedBranch(IMessageStoreService messageStore, Message source, string content, string? thinking)
        {
            ArgumentNullException.ThrowIfNull(content);
            var draft = MessageEditDraft.FromMessage(source);
            draft.Content = content;
            draft.Thinking = thinking;
            return AddEditedBranch(messageStore, source, draft);
        }

        /// <summary>
        /// 以 <paramref name="source"/> 为模板创建一条应用高级编辑草稿的新同级分支并选中，然后持久化。
        /// 新分支总是获得新的 Id（忽略草稿中的 <see cref="MessageEditDraft.Id"/>），且是叶子节点。
        /// 原节点及其子树保持不变。持久化失败时回滚内存中的树修改并重新抛出异常。
        /// </summary>
        public Message AddEditedBranch(IMessageStoreService messageStore, Message source, MessageEditDraft draft)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(messageStore);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(draft);
            EnsureEditableSource(source);

            var branch = source.CloneNode(preserveId: false);
            ApplyEditDraft(branch, draft);

            Guid? previousActive = source.ParentId is Guid parentId && _allMessages.TryGetValue(parentId, out var parent)
                ? parent.ActiveChildId
                : ActiveRootMessageId;

            AddBranch(source, branch);
            try
            {
                SaveMessage(messageStore, branch);
            }
            catch
            {
                RollbackAddedBranch(source, branch, previousActive);
                throw;
            }

            return branch;
        }

        /// <summary>
        /// 就地应用高级编辑草稿（可同时修改 Id）。修改 Id 时同步重映射父节点/根列表/子节点的引用，
        /// 并把存储中的旧 Id 记录替换为新记录；其它字段通过 <see cref="SaveMessage"/> 落库。
        /// 树结构字段不在草稿中，不会被修改。持久化失败时回滚内存与已写入的存储并重新抛出异常。
        /// </summary>
        public Message ApplyMessageEdit(IMessageStoreService messageStore, Message source, MessageEditDraft draft)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(messageStore);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(draft);
            EnsureEditableSource(source);
            if (draft.Id == Guid.Empty)
                throw new ArgumentException("Message Id must not be empty.", nameof(draft));
            if (draft.Id != source.Id && _allMessages.ContainsKey(draft.Id))
                throw new InvalidOperationException($"Message '{draft.Id}' already exists in chat '{Guid}'.");

            var oldId = source.Id;
            var newId = draft.Id;
            var snapshot = CaptureEditSnapshot(source);

            try
            {
                ApplyEditDraft(source, draft);
                if (newId != oldId)
                    RemapMessageId(source, oldId, newId);
                UpdateSummaryFromActivePath();

                SaveMessage(messageStore, source);
                if (newId != oldId)
                {
                    foreach (var childId in snapshot.Children)
                        messageStore.UpdateMessage(Guid, _allMessages[childId]);
                    messageStore.DeleteMessage(Guid, snapshot.State);
                }
            }
            catch
            {
                RestoreEditSnapshot(source, snapshot);
                TryRestoreStoreAfterEditFailure(messageStore, source, snapshot, newId);
                throw;
            }

            return source;
        }

        private void EnsureEditableSource(Message source)
        {
            if (!_allMessages.TryGetValue(source.Id, out var existing) || !ReferenceEquals(existing, source))
                throw new InvalidOperationException($"Message '{source.Id}' is not in chat '{Guid}'.");
            if (source.IsGenerating)
                throw new InvalidOperationException(
                    $"Message '{source.Id}' is still generating and cannot be edited.");
        }

        private static void ApplyEditDraft(Message target, MessageEditDraft draft)
        {
            target.sender = draft.Sender;
            target.timestamp = draft.Timestamp;
            target.Content = draft.Content;
            target.Thinking = draft.Thinking;
            target.ApiMessageId = draft.ApiMessageId;
            target.ToolCalls = CloneToolCalls(draft.ToolCalls);
            target.Images = CloneMessageImages(draft.Images);
            target.CustomProperties = draft.CustomProperties == null
                ? null
                : new Dictionary<string, object>(draft.CustomProperties);
            target.ProviderData = draft.ProviderData == null
                ? null
                : new Dictionary<string, string>(draft.ProviderData);
            target.GenerationMetadata = draft.GenerationMetadata == null
                ? null
                : new Dictionary<string, object>(draft.GenerationMetadata);
            target.Metadata = draft.Metadata == null
                ? new Dictionary<string, object>()
                : new Dictionary<string, object>(draft.Metadata);
        }

        private static List<ToolCall>? CloneToolCalls(List<ToolCall>? calls)
            => calls?.Select(call => new ToolCall
            {
                name = call.name,
                id = call.id,
                arguments = call.arguments,
                index = call.index
            }).ToList();

        private static List<MessageImage>? CloneMessageImages(List<MessageImage>? images)
            => images?.Select(image => new MessageImage
            {
                MimeType = image.MimeType,
                Base64 = image.Base64,
                FileName = image.FileName
            }).ToList();

        private sealed class MessageEditSnapshot
        {
            public required Message State { get; init; }
            public required Guid OldId { get; init; }
            public required List<Guid> Children { get; init; }
            public Message? Parent { get; init; }
            public int IndexInParent { get; init; }
            public Guid? ParentActiveChildId { get; init; }
            public int RootIndex { get; init; }
            public Guid? ActiveRootMessageId { get; init; }
        }

        private MessageEditSnapshot CaptureEditSnapshot(Message source)
        {
            Message? parent = null;
            int indexInParent = -1;
            Guid? parentActiveChildId = null;
            int rootIndex = -1;

            if (source.ParentId is Guid parentId)
            {
                if (!_allMessages.TryGetValue(parentId, out parent))
                    throw new InvalidOperationException($"Parent message '{parentId}' is not in chat '{Guid}'.");
                indexInParent = parent.Children.IndexOf(source.Id);
                if (indexInParent < 0)
                    throw new InvalidOperationException(
                        $"Message '{source.Id}' is not listed in parent '{parentId}' children.");
                parentActiveChildId = parent.ActiveChildId;
            }
            else
            {
                rootIndex = RootMessageIds.IndexOf(source.Id);
                if (rootIndex < 0)
                    throw new InvalidOperationException($"Message '{source.Id}' is not a root branch of chat '{Guid}'.");
            }

            foreach (var childId in source.Children)
            {
                if (!_allMessages.ContainsKey(childId))
                    throw new InvalidOperationException(
                        $"Message '{source.Id}' references missing child '{childId}' in chat '{Guid}'.");
            }

            return new MessageEditSnapshot
            {
                State = source.CloneNode(preserveId: true),
                OldId = source.Id,
                Children = new List<Guid>(source.Children),
                Parent = parent,
                IndexInParent = indexInParent,
                ParentActiveChildId = parentActiveChildId,
                RootIndex = rootIndex,
                ActiveRootMessageId = ActiveRootMessageId
            };
        }

        private void RemapMessageId(Message source, Guid oldId, Guid newId)
        {
            if (!_allMessages.Remove(oldId))
                throw new InvalidOperationException($"Message '{oldId}' is not in chat '{Guid}'.");
            _allMessages[newId] = source;
            source.Id = newId;

            if (source.ParentId is Guid parentId)
            {
                if (!_allMessages.TryGetValue(parentId, out var parent))
                    throw new InvalidOperationException($"Parent message '{parentId}' is not in chat '{Guid}'.");
                int index = parent.Children.IndexOf(oldId);
                if (index < 0)
                    throw new InvalidOperationException(
                        $"Message '{oldId}' is not listed in parent '{parentId}' children.");
                parent.Children[index] = newId;
                if (parent.ActiveChildId == oldId)
                    parent.ActiveChildId = newId;
            }
            else
            {
                int index = RootMessageIds.IndexOf(oldId);
                if (index < 0)
                    throw new InvalidOperationException($"Message '{oldId}' is not a root branch of chat '{Guid}'.");
                RootMessageIds[index] = newId;
                if (ActiveRootMessageId == oldId)
                    ActiveRootMessageId = newId;
            }

            foreach (var childId in source.Children)
            {
                if (!_allMessages.TryGetValue(childId, out var child))
                    throw new InvalidOperationException(
                        $"Message '{source.Id}' references missing child '{childId}' in chat '{Guid}'.");
                child.ParentId = newId;
            }

            RebuildActivePath();
        }

        private void RestoreEditSnapshot(Message source, MessageEditSnapshot snapshot)
        {
            _allMessages.Remove(source.Id);
            _allMessages.Remove(snapshot.OldId);
            CopyEditableFields(source, snapshot.State);
            _allMessages[snapshot.OldId] = source;

            if (snapshot.Parent != null)
            {
                if (snapshot.IndexInParent >= 0 && snapshot.IndexInParent < snapshot.Parent.Children.Count)
                    snapshot.Parent.Children[snapshot.IndexInParent] = snapshot.OldId;
                snapshot.Parent.ActiveChildId = snapshot.ParentActiveChildId;
            }
            else if (snapshot.RootIndex >= 0 && snapshot.RootIndex < RootMessageIds.Count)
            {
                RootMessageIds[snapshot.RootIndex] = snapshot.OldId;
                ActiveRootMessageId = snapshot.ActiveRootMessageId;
            }

            foreach (var childId in snapshot.Children)
            {
                if (_allMessages.TryGetValue(childId, out var child))
                    child.ParentId = snapshot.OldId;
            }

            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        private static void CopyEditableFields(Message target, Message snapshot)
        {
            target.Id = snapshot.Id;
            target.sender = snapshot.sender;
            target.timestamp = snapshot.timestamp;
            target.Content = snapshot.Content;
            target.Thinking = snapshot.Thinking;
            target.ApiMessageId = snapshot.ApiMessageId;
            target.ToolCalls = CloneToolCalls(snapshot.ToolCalls);
            target.Images = CloneMessageImages(snapshot.Images);
            target.CustomProperties = snapshot.CustomProperties == null
                ? null
                : new Dictionary<string, object>(snapshot.CustomProperties);
            target.ProviderData = snapshot.ProviderData == null
                ? null
                : new Dictionary<string, string>(snapshot.ProviderData);
            target.GenerationMetadata = snapshot.GenerationMetadata == null
                ? null
                : new Dictionary<string, object>(snapshot.GenerationMetadata);
            target.Metadata = new Dictionary<string, object>(snapshot.Metadata);
        }

        private void TryRestoreStoreAfterEditFailure(
            IMessageStoreService messageStore, Message source, MessageEditSnapshot snapshot, Guid attemptedId)
        {
            if (attemptedId != snapshot.OldId)
            {
                var newRecord = new Message
                {
                    Id = attemptedId,
                    sender = source.sender,
                    timestamp = source.timestamp
                };
                TryStoreAction(messageStore,
                    () => messageStore.DeleteMessage(Guid, newRecord),
                    "delete the new record", attemptedId);
            }

            TryStoreAction(messageStore,
                () => messageStore.UpdateMessage(Guid, source),
                "restore the original record", snapshot.OldId);

            if (snapshot.Parent != null)
            {
                TryStoreAction(messageStore,
                    () => messageStore.UpdateMessage(Guid, snapshot.Parent),
                    "restore the parent record", snapshot.Parent.Id);
            }

            if (attemptedId != snapshot.OldId)
            {
                foreach (var childId in snapshot.Children)
                {
                    if (_allMessages.TryGetValue(childId, out var child))
                        TryStoreAction(messageStore,
                            () => messageStore.UpdateMessage(Guid, child),
                            "restore the child record", child.Id);
                }
            }
        }

        private void TryStoreAction(IMessageStoreService messageStore, Action action, string what, Guid messageId)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex,
                    "[Chat] Failed to {Action} for message {MessageId} while rolling back a failed edit in chat {ChatGuid}.",
                    what, messageId, Guid);
            }
        }

        private void RollbackAddedBranch(Message source, Message branch, Guid? previousActive)
        {
            _allMessages.Remove(branch.Id);
            if (source.ParentId is Guid parentId && _allMessages.TryGetValue(parentId, out var parent))
            {
                parent.Children.Remove(branch.Id);
                parent.ActiveChildId = previousActive;
            }
            else
            {
                RootMessageIds.Remove(branch.Id);
                ActiveRootMessageId = previousActive;
            }
            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        /// <summary>
        /// 在活动路径的指定位置插入一条消息。index 为 0 时把现有根分支整体挂到新消息下；
        /// 其余位置把该位置所在分支组整体挂到新消息下，保持链式顺序。
        /// </summary>
        public void InsertMessageAtActiveIndex(int index, Message message)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(message);
            if (index < 0 || index > Messages.Count)
                throw new ArgumentOutOfRangeException(nameof(index), index,
                    $"Insert index must be between 0 and {Messages.Count} for chat '{Guid}'.");
            EnsureNewNode(message);

            if (index == Messages.Count)
            {
                AddMessage(message);
                return;
            }

            if (index == 0)
            {
                var oldRoots = RootMessageIds.ToList();
                var oldActive = ActiveRootMessageId;
                foreach (var id in oldRoots)
                {
                    if (_allMessages.TryGetValue(id, out var node))
                        node.ParentId = message.Id;
                }
                message.ParentId = null;
                message.Children = oldRoots;
                message.ActiveChildId = oldActive is Guid oldActiveRoot && oldRoots.Contains(oldActiveRoot)
                    ? oldActiveRoot
                    : oldRoots.FirstOrDefault() is Guid firstRoot && firstRoot != Guid.Empty ? firstRoot : null;
                RootMessageIds = new List<Guid> { message.Id };
                ActiveRootMessageId = message.Id;
                _allMessages[message.Id] = message;
                RebuildActivePath();
                UpdateSummaryFromActivePath();
                return;
            }

            var previous = Messages[index - 1];
            var oldChildren = previous.Children.ToList();
            var oldActiveChild = previous.ActiveChildId;
            foreach (var id in oldChildren)
            {
                if (_allMessages.TryGetValue(id, out var child))
                    child.ParentId = message.Id;
            }

            message.ParentId = previous.Id;
            message.Children = oldChildren;
            message.ActiveChildId = oldActiveChild is Guid active && oldChildren.Contains(active)
                ? active
                : oldChildren.FirstOrDefault() is Guid first && first != Guid.Empty ? first : null;
            previous.Children = new List<Guid> { message.Id };
            previous.ActiveChildId = message.Id;
            _allMessages[message.Id] = message;
            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        public void InsertMessage(IMessageStoreService messageStore, int index, Message message)
        {
            InsertMessageAtActiveIndex(index, message);
            SaveAllMessages(messageStore);
        }

        /// <summary>
        /// 删除单条消息并把它的子节点按顺序提升到父节点/根位置，保留后续消息。
        /// 对应旧版“删除单条消息”的语义。
        /// </summary>
        public void DeleteMessage(IMessageStoreService? messageStore, Message message)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(message);
            if (!_allMessages.TryGetValue(message.Id, out var existing) || !ReferenceEquals(existing, message))
                throw new InvalidOperationException($"Message '{message.Id}' is not in chat '{Guid}'.");
            if (message.Children.Any(id => !_allMessages.ContainsKey(id)))
                throw new InvalidOperationException(
                    $"Message '{message.Id}' references a missing child and cannot be deleted safely.");

            var parent = message.ParentId is Guid parentId && _allMessages.TryGetValue(parentId, out var p) ? p : null;
            var promoted = message.Children.Select(id => _allMessages[id]).ToList();
            var promotedActive = message.ActiveChildId is Guid active && promoted.Any(c => c.Id == active)
                ? active
                : promoted.FirstOrDefault()?.Id;

            if (parent != null)
            {
                int index = parent.Children.IndexOf(message.Id);
                if (index < 0)
                    throw new InvalidOperationException(
                        $"Message '{message.Id}' is not listed in parent '{parent.Id}' children.");
                parent.Children.RemoveAt(index);
                parent.Children.InsertRange(index, promoted.Select(c => c.Id));
                if (parent.ActiveChildId == message.Id)
                {
                    parent.ActiveChildId = promotedActive ?? PickSibling(parent.Children, index);
                    messageStore?.UpdateMessage(Guid, parent);
                }

                foreach (var child in promoted)
                {
                    child.ParentId = parent.Id;
                    messageStore?.UpdateMessage(Guid, child);
                }
                if (parent.ActiveChildId is Guid current && !parent.Children.Contains(current))
                {
                    parent.ActiveChildId = PickSibling(parent.Children, Math.Min(index, parent.Children.Count));
                    messageStore?.UpdateMessage(Guid, parent);
                }
            }
            else
            {
                int index = RootMessageIds.IndexOf(message.Id);
                if (index < 0)
                    throw new InvalidOperationException($"Message '{message.Id}' is not a root branch of chat '{Guid}'.");
                RootMessageIds.RemoveAt(index);
                RootMessageIds.InsertRange(index, promoted.Select(c => c.Id));
                if (ActiveRootMessageId == message.Id)
                    ActiveRootMessageId = promotedActive ?? PickSibling(RootMessageIds, index);

                foreach (var child in promoted)
                {
                    child.ParentId = null;
                    messageStore?.UpdateMessage(Guid, child);
                }
            }

            _allMessages.Remove(message.Id);
            messageStore?.DeleteMessage(Guid, message);
            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        /// <summary>删除该节点及其全部后代（整条分支）。对应 Shift+删除。</summary>
        public void DeleteSubtree(IMessageStoreService? messageStore, Message message)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(message);
            if (!_allMessages.TryGetValue(message.Id, out var existing) || !ReferenceEquals(existing, message))
                throw new InvalidOperationException($"Message '{message.Id}' is not in chat '{Guid}'.");

            var removed = CollectSubtreeNodes(message);
            var parent = message.ParentId is Guid parentId && _allMessages.TryGetValue(parentId, out var p) ? p : null;

            if (parent != null)
            {
                int index = parent.Children.IndexOf(message.Id);
                if (index < 0)
                    throw new InvalidOperationException(
                        $"Message '{message.Id}' is not listed in parent '{parent.Id}' children.");
                parent.Children.RemoveAt(index);
                if (parent.ActiveChildId == message.Id)
                {
                    parent.ActiveChildId = PickSibling(parent.Children, index);
                    messageStore?.UpdateMessage(Guid, parent);
                }
            }
            else
            {
                int index = RootMessageIds.IndexOf(message.Id);
                if (index < 0)
                    throw new InvalidOperationException($"Message '{message.Id}' is not a root branch of chat '{Guid}'.");
                RootMessageIds.RemoveAt(index);
                if (ActiveRootMessageId == message.Id)
                    ActiveRootMessageId = PickSibling(RootMessageIds, index);
            }

            foreach (var node in removed)
            {
                _allMessages.Remove(node.Id);
                messageStore?.DeleteMessage(Guid, node);
            }

            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        public int CountSubtree(Message message)
        {
            ArgumentNullException.ThrowIfNull(message);
            return CollectSubtreeNodes(message).Count;
        }

        private List<Message> CollectSubtreeNodes(Message root)
        {
            var result = new List<Message>();
            var visited = new HashSet<Guid>();
            var stack = new Stack<Message>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!visited.Add(node.Id)) continue;
                result.Add(node);
                foreach (var childId in node.Children)
                {
                    if (!_allMessages.TryGetValue(childId, out var child))
                        throw new InvalidOperationException(
                            $"Message '{node.Id}' references missing child '{childId}' in chat '{Guid}'.");
                    stack.Push(child);
                }
            }
            return result;
        }

        private static Guid? PickSibling(IReadOnlyList<Guid> ids, int preferredIndex)
        {
            if (ids.Count == 0) return null;
            if (preferredIndex < 0) preferredIndex = 0;
            if (preferredIndex >= ids.Count) preferredIndex = ids.Count - 1;
            return ids[preferredIndex];
        }

        private void EnsureNewNode(Message message)
        {
            if (_allMessages.Count == 0 && RootMessageIds.Count > 0)
                throw new InvalidOperationException(
                    $"Chat '{Guid}' has persisted roots that are not loaded; load messages before modifying the tree.");
            if (message.Id == Guid.Empty)
                message.Id = Guid.NewGuid();
            if (_allMessages.ContainsKey(message.Id))
                throw new InvalidOperationException($"Message '{message.Id}' already exists in chat '{Guid}'.");
            if (message.Children.Count > 0)
                throw new InvalidOperationException(
                    $"New message '{message.Id}' must not already carry children; add its subtree explicitly.");
            message.ActiveChildId = null;
        }

        // ---- 持久化 ----

        public void LoadAllMessages(IMessageStoreService messageStore, IKVDataService? kvDataService = null)
        {
            // 加载即接管：旧实例/旧生成快照从这一刻起失去写入权。
            ClaimWriteLease();

            if (Messages == null)
                Messages = new ObservableCollection<Message>();
            else
                Messages.Clear();

            int count = messageStore.GetMessageCount(Guid);
            var loaded = messageStore.GetMessages(Guid, 0, count);
            if (loaded.Count != count)
                throw new InvalidDataException(
                    $"Chat '{Guid}' message count mismatch: store reported {count}, returned {loaded.Count}.");
            _allMessages = new Dictionary<Guid, Message>();
            foreach (var msg in loaded)
            {
                if (msg.Id == Guid.Empty)
                    msg.Id = Guid.NewGuid();
                if (!_allMessages.TryAdd(msg.Id, msg))
                    throw new InvalidDataException(
                        $"Chat '{Guid}' contains duplicate message id '{msg.Id}' in the message store.");
            }

            bool anyLegacy = loaded.Any(m => m.IsLegacyFormat);
            bool allLegacy = loaded.All(m => m.IsLegacyFormat);
            if (anyLegacy && !allLegacy)
                throw new InvalidDataException(
                    $"Chat '{Guid}' mixes legacy and tree-format messages; refusing to guess a tree shape.");
            if (anyLegacy)
            {
                MigrateLegacyTree(messageStore, loaded, kvDataService);
            }
            else
            {
                NormalizeLoadedTree(loaded, out var repaired);
                var error = ValidateTree();
                if (error != null)
                    throw new InvalidDataException($"Chat '{Guid}' has an invalid message tree: {error}");
                RebuildActivePath();
                UpdateSummaryFromActivePath();
                if (repaired)
                {
                    SaveAllMessages(messageStore);
                    if (kvDataService != null)
                        Save(kvDataService);
                }
            }
        }

        public void SaveMessage(IMessageStoreService messageStore, Message message)
        {
            EnsureWritable();
            ArgumentNullException.ThrowIfNull(messageStore);
            ArgumentNullException.ThrowIfNull(message);

            var replaced = message.NormalizeInvalidUnicode();
            if (replaced > 0)
            {
                _logger?.LogWarning(
                    "[Chat] Message {MessageId} in chat {ChatGuid} contained {Count} unpaired UTF-16 surrogate(s); " +
                    "replaced with U+FFFD before persistence.",
                    message.Id, Guid, replaced);
            }

            var existing = messageStore.GetMessage(Guid, message.Id);
            var isNew = existing == null;
            Message? parent = message.ParentId is Guid parentId
                && _allMessages.TryGetValue(parentId, out var resolvedParent)
                    ? resolvedParent
                    : null;

            try
            {
                if (isNew)
                    messageStore.InsertMessage(Guid, message);
                else
                    messageStore.UpdateMessage(Guid, message);

                // 节点自己的状态和父节点的 children/active child 是一个原子结构单元。
                if (parent != null)
                    messageStore.UpdateMessage(Guid, parent);
            }
            catch
            {
                // 父节点写入失败时，刚插入的子节点会成为存储里的孤儿（重新加载会因父节点
                // 的 Children 与存储不一致而失败）。尽力撤销本次插入；补偿失败只记录，
                // 不掩盖真正的写入异常。
                if (isNew)
                {
                    TryStoreAction(messageStore,
                        () => messageStore.DeleteMessage(Guid, message),
                        "remove a newly inserted message after the parent write failed", message.Id);
                }
                throw;
            }

            MessageCount = _allMessages.Count;
            UpdateSummaryFromActivePath();
        }

        /// <summary>
        /// 撤销一次刚由 <see cref="AddMessage"/> 追加到活动路径的节点。
        /// 仅供持久化失败后的内存回滚使用：不触碰父节点之外的其它分支，也不写存储。
        /// </summary>
        internal void RollbackAppendedMessage(Message message)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (!_allMessages.TryGetValue(message.Id, out var existing) || !ReferenceEquals(existing, message))
                throw new InvalidOperationException(
                    $"Message '{message.Id}' is not the appended node in chat '{Guid}' and cannot be rolled back.");

            if (message.ParentId is Guid parentId && _allMessages.TryGetValue(parentId, out var parent))
            {
                parent.Children.Remove(message.Id);
                if (parent.ActiveChildId == message.Id)
                    parent.ActiveChildId = parent.Children.Count > 0 ? parent.Children[^1] : null;
            }
            else
            {
                RootMessageIds.Remove(message.Id);
                if (ActiveRootMessageId == message.Id)
                    ActiveRootMessageId = RootMessageIds.Count > 0 ? RootMessageIds[^1] : null;
            }

            _allMessages.Remove(message.Id);
            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        /// <summary>
        /// 用一条线性消息链接管当前 Chat（虚拟会话/SubAgent 使用），不写入任何存储。
        /// 这会重置节点上的 ParentId/Children/ActiveChild 字段，使每个节点只有一个后续节点。
        /// </summary>
        public void SetLinearMessages(IEnumerable<Message> messages)
        {
            ArgumentNullException.ThrowIfNull(messages);

            _allMessages = new Dictionary<Guid, Message>();
            RootMessageIds = new List<Guid>();
            ActiveRootMessageId = null;
            Messages.Clear();

            Message? previous = null;
            foreach (var message in messages)
            {
                ArgumentNullException.ThrowIfNull(message);
                if (message.Id == Guid.Empty)
                    message.Id = Guid.NewGuid();
                if (!_allMessages.TryAdd(message.Id, message))
                    throw new InvalidOperationException(
                        $"Linear chat '{Guid}' contains duplicate message id '{message.Id}'.");

                message.Children = new List<Guid>();
                message.ActiveChildId = null;
                message.ParentId = previous?.Id;
                if (previous != null)
                {
                    previous.Children = new List<Guid> { message.Id };
                    previous.ActiveChildId = message.Id;
                }
                else
                {
                    RootMessageIds.Add(message.Id);
                    ActiveRootMessageId = message.Id;
                }

                previous = message;
            }

            RebuildActivePath();
            UpdateSummaryFromActivePath();
        }

        public void SaveAllMessages(IMessageStoreService messageStore)
        {
            EnsureWritable();
            messageStore.DeleteAllMessages(Guid);
            foreach (var message in _allMessages.Values)
            {
                messageStore.InsertMessage(Guid, message);
            }
            UpdateSummaryFromActivePath();
        }

        // ---- 校验/迁移 ----

        /// <summary>校验树结构。返回 null 表示合法，否则返回具体错误。</summary>
        public string? ValidateTree()
        {
            if (RootMessageIds == null)
                return "root message list is null";
            if (RootMessageIds.Count != RootMessageIds.Distinct().Count())
                return "root message list contains duplicate ids";

            var rooted = new HashSet<Guid>();
            foreach (var rootId in RootMessageIds)
            {
                if (!_allMessages.TryGetValue(rootId, out var root))
                    return $"root message '{rootId}' is missing";
                if (root.ParentId != null)
                    return $"root message '{rootId}' has parent '{root.ParentId}'";
                if (!rooted.Add(rootId))
                    return $"root message '{rootId}' appears more than once";
            }

            foreach (var node in _allMessages.Values)
            {
                if (node.Id == Guid.Empty)
                    return "message with empty id exists";
                if (node.Children.Count != node.Children.Distinct().Count())
                    return $"message '{node.Id}' children contain duplicates";
                if (node.Children.Count > 0)
                {
                    if (node.ActiveChildId is not Guid active || !node.Children.Contains(active))
                        return $"message '{node.Id}' has no valid active child";
                }
                else if (node.ActiveChildId != null)
                {
                    return $"leaf message '{node.Id}' has an active child";
                }

                foreach (var childId in node.Children)
                {
                    if (!_allMessages.TryGetValue(childId, out var child))
                        return $"message '{node.Id}' references missing child '{childId}'";
                    if (child.ParentId != node.Id)
                        return $"child '{childId}' has parent '{child.ParentId}', expected '{node.Id}'";
                }

                if (node.ParentId is Guid parentId)
                {
                    if (!_allMessages.TryGetValue(parentId, out var parent))
                        return $"message '{node.Id}' references missing parent '{parentId}'";
                    if (!parent.Children.Contains(node.Id))
                        return $"parent '{parentId}' does not list child '{node.Id}'";
                }
                else if (!RootMessageIds.Contains(node.Id))
                {
                    return $"message '{node.Id}' has no parent and is not a root branch";
                }
            }

            if (RootMessageIds.Count > 0)
            {
                if (ActiveRootMessageId is not Guid activeRoot || !RootMessageIds.Contains(activeRoot))
                    return "active root message is missing or not a root branch";
            }
            else if (ActiveRootMessageId != null)
            {
                return "chat has an active root message but no root branches";
            }

            var visited = new HashSet<Guid>();
            var stack = new Stack<Guid>(RootMessageIds.AsEnumerable().Reverse());
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                if (!visited.Add(id)) continue;
                if (!_allMessages.TryGetValue(id, out var node)) continue;
                foreach (var child in node.Children.AsEnumerable().Reverse())
                    stack.Push(child);
            }
            if (visited.Count != _allMessages.Count)
                return $"{_allMessages.Count - visited.Count} message(s) are unreachable from the roots";

            return null;
        }

        private void NormalizeLoadedTree(IReadOnlyList<Message> loaded, out bool repaired)
        {
            bool changed = false;
            void Change(string reason)
            {
                _logger?.LogWarning(
                    "[Chat] Chat {ChatGuid} message tree needed recovery: {Reason}.", Guid, reason);
                changed = true;
            }

            if (RootMessageIds == null)
            {
                RootMessageIds = new List<Guid>();
                Change("RootMessageIds was null");
            }
            if (RootMessageIds.Count == 0 && _allMessages.Count > 0)
            {
                var loadedIndex = new Dictionary<Guid, int>();
                for (int i = 0; i < loaded.Count; i++)
                    loadedIndex[loaded[i].Id] = i;
                var derived = _allMessages.Values
                    .Where(m => m.ParentId == null)
                    .OrderBy(m => m.timestamp)
                    .ThenBy(m => loadedIndex.TryGetValue(m.Id, out var idx) ? idx : int.MaxValue)
                    .Select(m => m.Id)
                    .ToList();
                RootMessageIds.AddRange(derived);
                Change("RootMessageIds was empty and root nodes were recovered from ParentId");
            }

            if (RootMessageIds.Count > 0
                && (ActiveRootMessageId is not Guid rootActive || !RootMessageIds.Contains(rootActive)))
            {
                ActiveRootMessageId = RootMessageIds[0];
                Change("ActiveRootMessageId was missing or invalid");
            }

            foreach (var node in _allMessages.Values)
            {
                var missingChildren = node.Children.Where(id => !_allMessages.ContainsKey(id)).ToList();
                if (missingChildren.Count > 0)
                {
                    node.Children.RemoveAll(id => !_allMessages.ContainsKey(id));
                    Change($"node '{node.Id}' references missing child(ren) " +
                           $"{string.Join(", ", missingChildren)}; removed the dangling reference(s)");
                }

                if (node.Children.Count <= 0)
                {
                    if (node.ActiveChildId != null)
                    {
                        node.ActiveChildId = null;
                        Change($"leaf '{node.Id}' had a stale ActiveChildId");
                    }
                    continue;
                }
                if (node.ActiveChildId is not Guid active || !node.Children.Contains(active))
                {
                    node.ActiveChildId = node.Children[0];
                    Change($"node '{node.Id}' had a missing or invalid ActiveChildId");
                }
            }
            repaired = changed;
        }

        private void MigrateLegacyTree(IMessageStoreService messageStore, List<Message> legacy, IKVDataService? kvDataService)
        {
            var built = BuildLegacyTree(legacy);
            _allMessages = new Dictionary<Guid, Message>();
            foreach (var group in built.Groups)
            {
                foreach (var node in group)
                    _allMessages[node.Id] = node;
            }
            RootMessageIds = built.RootIds;
            ActiveRootMessageId = built.ActiveRootId;
            var error = ValidateTree();
            if (error != null)
                throw new InvalidDataException(
                    $"Chat '{Guid}' legacy data produced an invalid message tree: {error}");

            foreach (var node in _allMessages.Values)
            {
                // 旧 Message 文档的 Id 被当前选中的版本继承；其余版本是新节点，Update 会插入它们。
                messageStore.UpdateMessage(Guid, node);
            }

            RebuildActivePath();
            UpdateSummaryFromActivePath();
            if (kvDataService != null)
                Save(kvDataService);
        }

        private sealed record BuiltLegacyTree(
            List<List<Message>> Groups,
            List<Guid> RootIds,
            Guid? ActiveRootId);

        private BuiltLegacyTree BuildLegacyTree(List<Message> legacy)
        {
            var ordered = legacy.Select((m, i) => (Message: m, Index: i)).ToList();
            bool allOrdered = ordered.All(x => x.Message.LegacyOrder >= 0);
            if (allOrdered)
            {
                ordered = ordered
                    .OrderBy(x => x.Message.LegacyOrder)
                    .ThenBy(x => x.Index)
                    .ToList();
            }
            else
            {
                ordered = ordered
                    .OrderBy(x => x.Message.timestamp)
                    .ThenBy(x => x.Index)
                    .ToList();
            }

            var usedIds = new HashSet<Guid>(legacy.Select(m => m.Id));
            var groups = new List<List<Message>>();
            var selectedNodes = new List<Message>();

            foreach (var (old, _) in ordered)
            {
                var versions = old.LegacyVersions is { Count: > 0 }
                    ? old.LegacyVersions
                    : null;
                int currentIndex = versions == null
                    ? 0
                    : Math.Clamp(old.LegacyCurrentVersionIndex, 0, versions.Count - 1);
                int versionCount = versions?.Count ?? 1;
                var nodes = new List<Message>(versionCount);
                Message? selected = null;

                for (int i = 0; i < versionCount; i++)
                {
                    bool isCurrent = i == currentIndex;
                    Guid id = isCurrent ? old.Id : NewUniqueId(usedIds);
                    var node = new Message
                    {
                        Id = id,
                        sender = old.sender,
                        timestamp = old.timestamp,
                        Images = CloneImages(old.Images),
                        Metadata = new Dictionary<string, object>(old.Metadata),
                        GenerationState = old.GenerationState,
                        ParentId = null,
                        Children = new List<Guid>(),
                        ActiveChildId = null
                    };

                    if (versions != null)
                        node.ApplyChatMessage(versions[i]);
                    else
                        node.ApplyChatMessage(old.ToChatMessage());

                    if (versions?[i].Images is { Count: > 0 } contentImages)
                    {
                        var merged = node.Images == null
                            ? new List<MessageImage>()
                            : node.Images.ToList();
                        merged.AddRange(contentImages.Select(image =>
                            MessageImage.FromBase64(image.Base64, image.MimeType)));
                        node.Images = merged;
                    }

                    node.ClearLegacyFormat();
                    nodes.Add(node);
                    if (isCurrent) selected = node;
                }

                groups.Add(nodes);
                selectedNodes.Add(selected!);
            }

            for (int i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                Message? previousSelected = i > 0 ? selectedNodes[i - 1] : null;
                foreach (var node in group)
                    node.ParentId = previousSelected?.Id;

                if (previousSelected != null)
                {
                    previousSelected.Children = group.Select(n => n.Id).ToList();
                    previousSelected.ActiveChildId = selectedNodes[i].Id;
                }
            }

            List<Guid> rootIds = groups.Count > 0
                ? groups[0].Select(n => n.Id).ToList()
                : new List<Guid>();
            Guid? activeRoot = groups.Count > 0 ? selectedNodes[0].Id : null;
            return new BuiltLegacyTree(groups, rootIds, activeRoot);
        }

        private static Guid NewUniqueId(HashSet<Guid> used)
        {
            Guid id;
            do { id = Guid.NewGuid(); } while (id == Guid.Empty || !used.Add(id));
            return id;
        }

        private static List<MessageImage>? CloneImages(List<MessageImage>? images)
        {
            if (images is not { Count: > 0 }) return null;
            return images.Select(image => new MessageImage
            {
                MimeType = image.MimeType,
                Base64 = image.Base64,
                FileName = image.FileName
            }).ToList();
        }
    }
}
