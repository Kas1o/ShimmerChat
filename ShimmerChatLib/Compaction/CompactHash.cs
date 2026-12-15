using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ShimmerChatLib.Compaction
{
    /// <summary>
    /// compact 前缀哈希的唯一实现。
    /// 只覆盖消息中会进入模型上下文、且已持久化的内容；生成状态等运行态字段不参与，
    /// 否则一次状态切换就会让摘要无故失效。字典键会排序，保证跨进程/跨机器稳定。
    /// </summary>
    public static class CompactHash
    {
        public static string Compute(IReadOnlyList<Message> messages)
        {
            ArgumentNullException.ThrowIfNull(messages);
            var array = new JArray();
            foreach (var message in messages)
                array.Add(Canonicalize(message));

            var json = array.ToString(Formatting.None);
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static string ComputePrefix(IReadOnlyList<Message> messages, int anchorIndex)
        {
            ArgumentNullException.ThrowIfNull(messages);
            if (anchorIndex < 0 || anchorIndex > messages.Count)
                throw new ArgumentOutOfRangeException(nameof(anchorIndex), anchorIndex,
                    $"Anchor index must be between 0 and {messages.Count}.");

            return Compute(messages.Take(anchorIndex).ToList());
        }

        private static JObject Canonicalize(Message message)
        {
            var current = message.CurrentVersion;
            var obj = new JObject
            {
                ["id"] = message.Id.ToString("N"),
                ["order"] = message.Order,
                ["sender"] = message.sender ?? "",
                ["timestamp_utc_ticks"] = message.timestamp.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                ["content"] = current?.Content ?? ""
            };

            if (current != null)
            {
                obj["thinking"] = current.thinking;
                obj["chat_message_id"] = current.id;

                if (current.toolCalls != null)
                {
                    obj["tool_calls"] = new JArray(current.toolCalls.Select(call => new JObject
                    {
                        ["name"] = call.name,
                        ["id"] = call.id,
                        ["arguments"] = call.arguments,
                        ["index"] = call.index
                    }));
                }

                if (current.Images != null)
                {
                    obj["images"] = new JArray(current.Images.Select(image => new JObject
                    {
                        ["mime_type"] = image.MimeType,
                        ["base64"] = image.Base64
                    }));
                }

                if (current.CustomProperties != null)
                    obj["custom_properties"] = CanonicalizeObject(current.CustomProperties);

                if (current.ProviderData != null)
                    obj["provider_data"] = CanonicalizeObject(current.ProviderData);
            }

            if (message.Images != null)
            {
                obj["message_images"] = new JArray(message.Images.Select(image => new JObject
                {
                    ["mime_type"] = image.MimeType,
                    ["base64"] = image.Base64,
                    ["file_name"] = image.FileName
                }));
            }

            return obj;
        }

        private static JToken CanonicalizeObject<T>(IReadOnlyDictionary<string, T> values)
        {
            var obj = new JObject();
            foreach (var pair in values.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                obj[pair.Key] = pair.Value == null
                    ? JValue.CreateNull()
                    : CanonicalizeToken(JToken.FromObject(pair.Value));
            }
            return obj;
        }

        private static JToken CanonicalizeToken(JToken token)
        {
            switch (token.Type)
            {
                case JTokenType.Object:
                    var obj = new JObject();
                    foreach (var property in ((JObject)token).Properties()
                                 .OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        obj[property.Name] = CanonicalizeToken(property.Value);
                    }
                    return obj;

                case JTokenType.Array:
                    return new JArray(((JArray)token).Select(CanonicalizeToken));

                default:
                    return token.DeepClone();
            }
        }
    }
}
