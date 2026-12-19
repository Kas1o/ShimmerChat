using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.API;
using SharperLLM.Util;

namespace ShimmerChatLib
{
    /// <summary>
    /// Message JSON 读写。新格式把完整消息状态直接写在节点上；读取旧格式时保留旧版本列表和旧
    /// Order 供 <see cref="Chat"/> 做一次性树迁移，但新格式不再写出 Version/Order 字段。
    /// </summary>
    public sealed class MessageJsonConverter : JsonConverter<Message>
    {
        private static readonly string[] LegacyVersionKeys = ["_versions", "_currentVersionIndex", "message"];

        public override Message? ReadJson(JsonReader reader, Type objectType, Message? existingValue,
            bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;

            var obj = JObject.Load(reader);
            var hasLegacyVersions = LegacyVersionKeys.Any(obj.ContainsKey);

            Message message;
            if (hasLegacyVersions)
            {
                message = ReadLegacy(obj, serializer);
            }
            else
            {
                var dto = obj.ToObject<MessageDto>(serializer) ?? new MessageDto();
                message = FromDto(dto);
                if (obj.TryGetValue("Order", StringComparison.OrdinalIgnoreCase, out var orderToken))
                    message.LegacyOrder = orderToken.Value<long?>() ?? -1;
            }

            return message;
        }

        private static Message ReadLegacy(JObject obj, JsonSerializer serializer)
        {
            List<ChatMessage> versions = [];
            if (obj["_versions"] is JArray array)
            {
                versions = array.ToObject<List<ChatMessage>>(serializer) ?? [];
            }
            else if (obj["message"] is JObject single)
            {
                var legacySingle = single.ToObject<ChatMessage>(serializer);
                if (legacySingle != null)
                    versions.Add(legacySingle);
            }

            if (versions.Count == 0)
            {
                versions.Add(new ChatMessage { Content = obj["Content"]?.Value<string>() ?? string.Empty });
            }

            var currentIndex = obj["_currentVersionIndex"]?.Value<int?>() ?? 0;
            if (currentIndex < 0 || currentIndex >= versions.Count)
                currentIndex = 0;
            var current = versions[currentIndex];

            var message = new Message
            {
                Id = obj["Id"]?.ToObject<Guid>(serializer) ?? Guid.NewGuid(),
                sender = obj["sender"]?.Value<string>() ?? string.Empty,
                timestamp = obj["timestamp"]?.ToObject<DateTime>(serializer) ?? DateTime.MinValue,
                Images = obj["Images"]?.ToObject<List<MessageImage>>(serializer),
                Metadata = obj["Metadata"]?.ToObject<Dictionary<string, object>>(serializer) ?? new Dictionary<string, object>(),
                GenerationState = ReadGenerationState(obj["GenerationState"], serializer)
            };
            message.ApplyChatMessage(current);
            message.LegacyVersions = versions;
            message.LegacyCurrentVersionIndex = currentIndex;
            if (obj.TryGetValue("Order", StringComparison.OrdinalIgnoreCase, out var orderToken))
                message.LegacyOrder = orderToken.Value<long?>() ?? -1;
            return message;
        }

        private static MessageGenerationState ReadGenerationState(JToken? token, JsonSerializer serializer)
        {
            if (token == null || token.Type == JTokenType.Null)
                return MessageGenerationState.Completed;

            try
            {
                return token.ToObject<MessageGenerationState>(serializer);
            }
            catch (Exception ex)
            {
                throw new JsonSerializationException(
                    $"Message.GenerationState value '{token}' is not a valid {nameof(MessageGenerationState)}.", ex);
            }
        }

        public override void WriteJson(JsonWriter writer, Message? value, JsonSerializer serializer)
        {
            if (value == null)
            {
                writer.WriteNull();
                return;
            }

            // 尚未迁移的旧消息在消息存储之间复制时必须保持旧版本列表与旧排序信息，
            // 否则 File/LiteDB 互迁会在 Chat 懒迁移之前丢掉非当前版本。
            if (value.LegacyVersions is { Count: > 0 } || value.LegacyOrder >= 0)
            {
                var legacyVersions = value.LegacyVersions is { Count: > 0 }
                    ? value.LegacyVersions
                    : new List<ChatMessage> { value.ToChatMessage() };
                int currentIndex = Math.Clamp(
                    value.LegacyVersions is { Count: > 0 } ? value.LegacyCurrentVersionIndex : 0,
                    0, legacyVersions.Count - 1);
                var legacy = new LegacyMessageDto
                {
                    Id = value.Id,
                    sender = value.sender,
                    timestamp = value.timestamp,
                    Order = value.LegacyOrder,
                    LegacyVersions = legacyVersions,
                    LegacyCurrentVersionIndex = currentIndex,
                    Images = value.Images,
                    Metadata = value.Metadata,
                    GenerationState = value.GenerationState
                };
                serializer.Serialize(writer, legacy);
                return;
            }

            var dto = new MessageDto
            {
                Id = value.Id,
                ParentId = value.ParentId,
                Children = value.Children,
                ActiveChildId = value.ActiveChildId,
                Content = value.Content,
                Thinking = value.Thinking,
                ApiMessageId = value.ApiMessageId,
                ToolCalls = value.ToolCalls,
                Images = value.Images,
                CustomProperties = value.CustomProperties,
                ProviderData = value.ProviderData,
                GenerationMetadata = value.GenerationMetadata,
                sender = value.sender,
                timestamp = value.timestamp,
                Metadata = value.Metadata,
                GenerationState = value.GenerationState
            };
            serializer.Serialize(writer, dto);
        }

        private static Message FromDto(MessageDto dto)
        {
            var message = new Message
            {
                Id = dto.Id == Guid.Empty ? Guid.NewGuid() : dto.Id,
                ParentId = dto.ParentId,
                Children = dto.Children == null ? new List<Guid>() : new List<Guid>(dto.Children),
                ActiveChildId = dto.ActiveChildId,
                Content = dto.Content ?? string.Empty,
                Thinking = dto.Thinking,
                ApiMessageId = dto.ApiMessageId,
                ToolCalls = dto.ToolCalls,
                Images = dto.Images,
                CustomProperties = dto.CustomProperties,
                ProviderData = dto.ProviderData,
                GenerationMetadata = dto.GenerationMetadata,
                sender = dto.sender ?? string.Empty,
                timestamp = dto.timestamp,
                Metadata = dto.Metadata ?? new Dictionary<string, object>(),
                GenerationState = dto.GenerationState
            };
            return message;
        }

        private sealed class MessageDto
        {
            public Guid Id { get; set; } = Guid.NewGuid();
            public Guid? ParentId { get; set; }
            public List<Guid>? Children { get; set; }
            public Guid? ActiveChildId { get; set; }
            public string? Content { get; set; } = string.Empty;
            public string? Thinking { get; set; }
            public string? ApiMessageId { get; set; }
            public List<ToolCall>? ToolCalls { get; set; }
            public List<MessageImage>? Images { get; set; }
            public Dictionary<string, object>? CustomProperties { get; set; }
            public Dictionary<string, string>? ProviderData { get; set; }
            public Dictionary<string, object>? GenerationMetadata { get; set; }
            public string? sender { get; set; } = string.Empty;
            public DateTime timestamp { get; set; }
            public Dictionary<string, object>? Metadata { get; set; }
            public MessageGenerationState GenerationState { get; set; } = MessageGenerationState.Completed;
        }

        private sealed class LegacyMessageDto
        {
            public Guid Id { get; set; }
            public string? sender { get; set; }
            public DateTime timestamp { get; set; }
            public long Order { get; set; } = -1;
            [JsonProperty("_versions")]
            public List<ChatMessage> LegacyVersions { get; set; } = new();
            [JsonProperty("_currentVersionIndex")]
            public int LegacyCurrentVersionIndex { get; set; }
            public List<MessageImage>? Images { get; set; }
            public Dictionary<string, object>? Metadata { get; set; }
            public MessageGenerationState GenerationState { get; set; }
        }
    }
}
