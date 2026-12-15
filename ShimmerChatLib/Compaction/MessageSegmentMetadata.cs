namespace ShimmerChatLib.Compaction
{
    /// <summary>
    /// 把聊天消息的来源与持久化 Metadata 转发到 <see cref="Generation.ContextSegment.Metadata"/> 的约定。
    /// Append Chat Messages 负责写入，后续的组合节点（如 Apply Compact）只读这些标记，
    /// 不再自己重新读取 Chat 历史。
    /// </summary>
    public static class MessageSegmentMetadata
    {
        /// <summary>来源消息 Id（字符串）。</summary>
        public const string MessageIdKey = "message_id";

        /// <summary>来源消息顺序号（long，唯一权威顺序）。</summary>
        public const string MessageOrderKey = "message_order";

        /// <summary>来源消息持久化 Metadata 的副本（字典）。</summary>
        public const string PersistentMetadataKey = "message_metadata";

        public static void Attach(IDictionary<string, object> fragmentMetadata, Message source)
        {
            ArgumentNullException.ThrowIfNull(fragmentMetadata);
            ArgumentNullException.ThrowIfNull(source);

            fragmentMetadata[MessageIdKey] = source.Id.ToString();
            fragmentMetadata[MessageOrderKey] = source.Order;
            fragmentMetadata[PersistentMetadataKey] = new Dictionary<string, object>(source.Metadata);
        }

        /// <summary>复制另一片段上的来源标记（图像搬运等派生片段使用）。</summary>
        public static void CopyProvenance(
            IDictionary<string, object> target,
            IReadOnlyDictionary<string, object> source)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(source);

            foreach (var key in new[] { MessageIdKey, MessageOrderKey, PersistentMetadataKey })
            {
                if (source.TryGetValue(key, out var value))
                    target[key] = value;
            }
        }

        public static bool TryGetMessageId(
            IReadOnlyDictionary<string, object> fragmentMetadata,
            out Guid messageId)
        {
            ArgumentNullException.ThrowIfNull(fragmentMetadata);
            messageId = Guid.Empty;

            if (!fragmentMetadata.TryGetValue(MessageIdKey, out var value))
                return false;

            if (value is Guid guid)
            {
                messageId = guid;
                return true;
            }

            return Guid.TryParse(value?.ToString(), out messageId);
        }

        public static bool TryGetPersistentMetadata(
            IReadOnlyDictionary<string, object> fragmentMetadata,
            out IReadOnlyDictionary<string, object>? metadata)
        {
            ArgumentNullException.ThrowIfNull(fragmentMetadata);
            metadata = null;

            if (!fragmentMetadata.TryGetValue(PersistentMetadataKey, out var value))
                return false;

            switch (value)
            {
                case IReadOnlyDictionary<string, object> readOnly:
                    metadata = readOnly;
                    return true;
                case IDictionary<string, object> dictionary:
                    metadata = new Dictionary<string, object>(dictionary);
                    return true;
                default:
                    return false;
            }
        }
    }
}
