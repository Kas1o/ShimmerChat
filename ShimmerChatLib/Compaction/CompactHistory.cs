namespace ShimmerChatLib.Compaction
{
    /// <summary>compact 锚点在会话中的位置与数据。</summary>
    public sealed record CompactAnchor(int Index, Message Message, CompactData Data);

    /// <summary>
    /// 从会话活动路径中定位 compact 锚点并验证其哈希。
    /// 锚点语义：锚点之前的所有消息被压缩，锚点自身的正文不参与回放，只使用
    /// <see cref="CompactAnchor.Data"/> 中的 compact 文本。
    /// </summary>
    public static class CompactHistory
    {
        /// <summary>
        /// 查找最新一条 compact 锚点。找不到返回 true + null；
        /// 存在 compact 键但数据损坏时返回 false，绝不静默跳过损坏锚点回退到旧锚点。
        /// </summary>
        public static bool TryFindLatest(
            IReadOnlyList<Message> messages,
            out CompactAnchor? anchor,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(messages);
            anchor = null;
            error = null;

            for (int i = messages.Count - 1; i >= 0; i--)
            {
                var message = messages[i];
                if (!CompactMetadata.HasCompact(message))
                    continue;

                if (!CompactMetadata.TryRead(message, out var data, out error))
                    return false;

                anchor = new CompactAnchor(i, message, data!);
                return true;
            }

            return true;
        }

        /// <summary>按锚点位置重新计算前缀哈希并核对数量与最后一条消息 Id。</summary>
        public static bool Verify(
            CompactAnchor anchor,
            IReadOnlyList<Message> messages,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentNullException.ThrowIfNull(messages);
            error = null;

            if (anchor.Index < 0 || anchor.Index >= messages.Count || !ReferenceEquals(messages[anchor.Index], anchor.Message))
            {
                error = "The compact anchor is not at the recorded position in the current message list.";
                return false;
            }

            var prefix = messages.Take(anchor.Index).ToList();
            var actualHash = CompactHash.Compute(prefix);
            if (!string.Equals(actualHash, anchor.Data.Hash, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Compact hash mismatch: stored '{anchor.Data.Hash}', computed '{actualHash}'.";
                return false;
            }

            if (anchor.Data.CompressedCount != prefix.Count)
            {
                error = $"Compact compressed_count mismatch: stored {anchor.Data.CompressedCount}, actual {prefix.Count}.";
                return false;
            }

            var expectedThrough = prefix.Count > 0 ? prefix[^1].Id.ToString() : null;
            var storedThrough = string.IsNullOrWhiteSpace(anchor.Data.CompressedThroughMessageId)
                ? null
                : anchor.Data.CompressedThroughMessageId;
            if (!string.Equals(storedThrough, expectedThrough, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Compact compressed_through_message_id mismatch: stored '{storedThrough ?? "(null)"}', " +
                        $"actual '{expectedThrough ?? "(null)"}'.";
                return false;
            }

            return true;
        }
    }
}
