using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ShimmerChatLib.Compaction
{
    /// <summary>compact 数据来源标识，写入 <see cref="CompactData.Source"/> 便于审计。</summary>
    public static class CompactSources
    {
        /// <summary>前生成阶段由当前环境 API 自动生成。</summary>
        public const string PreGenerationAuto = "pre_generation_auto";

        /// <summary>后生成阶段要求模型输出的交接消息。</summary>
        public const string PostGenerationRequest = "post_generation_request";
    }

    /// <summary>
    /// 一条 compact 锚点消息持久化的摘要数据。
    /// 当前活动路径上锚点之前的所有消息构成被压缩前缀，<see cref="Hash"/> 与
    /// <see cref="CompressedCount"/> 用于在消费时验证摘要仍然对应当前历史。
    /// </summary>
    public sealed class CompactData
    {
        [JsonProperty("text")]
        public string Text { get; set; } = "";

        [JsonProperty("source")]
        public string Source { get; set; } = "";

        /// <summary>压缩前缀的规范化 SHA-256（小写十六进制）。</summary>
        [JsonProperty("hash")]
        public string Hash { get; set; } = "";

        /// <summary>被压缩的前缀消息数量。</summary>
        [JsonProperty("compressed_count")]
        public int CompressedCount { get; set; }

        /// <summary>最后一条被压缩消息的 Id（前缀为空时为 null）。</summary>
        [JsonProperty("compressed_through_message_id")]
        public string? CompressedThroughMessageId { get; set; }

        [JsonProperty("created_at_utc")]
        public DateTime CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// <see cref="Message.Metadata"/> 中 compact 数据的唯一读写入口。
    /// 数据以 JSON 字符串存储，避免 Newtonsoft 将 <c>object</c> 值反序列化成 JObject 后
    /// 各调用方对类型做出不同假设。
    /// </summary>
    public static class CompactMetadata
    {
        /// <summary>消息持久化 Metadata 中保存 compact 数据的键。</summary>
        public const string MetadataKey = "compact";

        /// <summary>后生成请求 compact 时，提示消息上的待处理标记键。</summary>
        public const string RequestMetadataKey = "compact_request";

        public static void Write(Message message, CompactData data)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(data);
            ValidateOrThrow(data);
            message.Metadata[MetadataKey] = JsonConvert.SerializeObject(data, Formatting.None);
        }

        public static bool HasCompact(Message message)
        {
            ArgumentNullException.ThrowIfNull(message);
            return message.Metadata.ContainsKey(MetadataKey);
        }

        public static bool TryRead(Message message, out CompactData? data, out string? error)
        {
            ArgumentNullException.ThrowIfNull(message);
            return TryRead(message.Metadata, out data, out error);
        }

        public static bool TryRead(
            IReadOnlyDictionary<string, object>? metadata,
            out CompactData? data,
            out string? error)
        {
            data = null;
            error = null;

            if (metadata == null || !metadata.TryGetValue(MetadataKey, out var raw))
            {
                error = $"Metadata['{MetadataKey}'] is missing.";
                return false;
            }

            try
            {
                switch (raw)
                {
                    case CompactData typed:
                        data = typed;
                        break;
                    case string json:
                        data = JsonConvert.DeserializeObject<CompactData>(json);
                        break;
                    case JObject jobj:
                        data = jobj.ToObject<CompactData>();
                        break;
                    default:
                        error = $"Metadata['{MetadataKey}'] has unsupported type '{(raw?.GetType().FullName ?? "null")}'.";
                        return false;
                }
            }
            catch (Exception ex)
            {
                error = $"Metadata['{MetadataKey}'] could not be parsed: {ex.Message}";
                return false;
            }

            if (data == null)
            {
                error = $"Metadata['{MetadataKey}'] is empty.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(data.Text))
            {
                error = $"Metadata['{MetadataKey}'].text is empty.";
                data = null;
                return false;
            }

            if (string.IsNullOrWhiteSpace(data.Hash))
            {
                error = $"Metadata['{MetadataKey}'].hash is empty.";
                data = null;
                return false;
            }

            if (data.CompressedCount < 0)
            {
                error = $"Metadata['{MetadataKey}'].compressed_count is negative ({data.CompressedCount}).";
                data = null;
                return false;
            }

            return true;
        }

        private static void ValidateOrThrow(CompactData data)
        {
            if (string.IsNullOrWhiteSpace(data.Text))
                throw new ArgumentException("Compact text must not be empty.", nameof(data));
            if (string.IsNullOrWhiteSpace(data.Hash))
                throw new ArgumentException("Compact hash must not be empty.", nameof(data));
            if (data.CompressedCount < 0)
                throw new ArgumentException("CompressedCount must not be negative.", nameof(data));
        }
    }
}
