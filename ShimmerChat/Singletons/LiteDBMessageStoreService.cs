using LiteDB;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using ShimmerChatLib;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Singletons
{
    public class LiteDBMessageStoreService : IMessageStoreService
    {
        private readonly LiteDatabase _database;
        private readonly ILiteCollection<MessageDocument> _collection;
        private readonly ILogger<LiteDBMessageStoreService>? _logger;

        public class MessageDocument
        {
            public ObjectId Id { get; set; } = ObjectId.NewObjectId();
            public Guid MessageGuid { get; set; }
            public Guid ChatGuid { get; set; }
            public string Sender { get; set; } = string.Empty;
            public string MessageJson { get; set; } = string.Empty;
        }

        public LiteDBMessageStoreService(LiteDatabase database, ILogger<LiteDBMessageStoreService>? logger = null)
        {
            _database = database;
            _logger = logger;
            _collection = _database.GetCollection<MessageDocument>("messages");
            _collection.EnsureIndex(x => x.ChatGuid);
            _collection.EnsureIndex(x => x.MessageGuid, true);
        }

        public void InsertMessage(Guid chatGuid, Message message)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message insert");
            if (message.Id == Guid.Empty)
                message.Id = Guid.NewGuid();

            var doc = new MessageDocument
            {
                MessageGuid = message.Id,
                ChatGuid = chatGuid,
                Sender = message.sender,
                MessageJson = SerializeMessage(chatGuid, message)
            };
            _collection.Insert(doc);
        }

        public void UpdateMessage(Guid chatGuid, Message message)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message update");
            var existing = _collection.FindOne(x => x.MessageGuid == message.Id);
            if (existing != null)
            {
                existing.Sender = message.sender;
                existing.MessageJson = SerializeMessage(chatGuid, message);
                _collection.Update(existing);
            }
            else
            {
                InsertMessage(chatGuid, message);
            }
        }

        /// <summary>
        /// LiteDB 的 BSON 编码使用严格 UTF-8：字符串里只要有一个未配对的 UTF-16 代理项，
        /// 插入/更新就会抛 EncoderFallbackException。MessageJson 是嵌套 JSON 字符串，
        /// 这里在序列化后统一规范为合法 UTF-16；Message 的直接字段通常已在 Chat.SaveMessage
        /// 中处理，此处同时兜底 Metadata 等嵌套文本。替换发生时记录告警，不静默改变内容。
        /// </summary>
        private string SerializeMessage(Guid chatGuid, Message message)
        {
            var json = JsonConvert.SerializeObject(message);
            var normalized = UnicodeText.ReplaceUnpairedSurrogates(json, out var replaced);
            if (replaced > 0)
            {
                _logger?.LogWarning(
                    "[LiteDBMessageStore] Message {MessageId} in chat {ChatGuid} contained {Count} unpaired " +
                    "UTF-16 surrogate(s) in its serialized payload; replaced with U+FFFD before BSON encoding.",
                    message.Id, chatGuid, replaced);
            }
            return normalized;
        }

        public void DeleteMessage(Guid chatGuid, Message message)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message delete");
            _collection.DeleteMany(x => x.MessageGuid == message.Id);
        }

        public Message? GetMessage(Guid chatGuid, Guid messageGuid)
        {
            var doc = _collection.FindOne(x => x.MessageGuid == messageGuid);
            return doc != null ? DeserializeMessage(doc.MessageJson) : null;
        }

        public List<Message> GetMessages(Guid chatGuid, int skip, int take)
        {
            // 消息存储只负责按节点 Id 存取，不承载会话顺序；树顺序由 Parent/Children 保存。
            var docs = _collection.Find(x => x.ChatGuid == chatGuid)
                .OrderBy(x => x.MessageGuid)
                .Skip(skip)
                .Take(take)
                .ToList();
            return docs.Select(d => DeserializeMessage(d.MessageJson)).ToList();
        }

        public int GetMessageCount(Guid chatGuid)
        {
            return _collection.Count(x => x.ChatGuid == chatGuid);
        }

        public void DeleteAllMessages(Guid chatGuid)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message delete-all");
            _collection.DeleteMany(x => x.ChatGuid == chatGuid);
        }

        public IEnumerable<Guid> GetAllChatGuids()
        {
            return _collection.FindAll()
                .Select(x => x.ChatGuid)
                .Distinct()
                .ToList();
        }

        private static Message DeserializeMessage(string json)
        {
            var msg = JsonConvert.DeserializeObject<Message>(json)
                ?? throw new InvalidOperationException("Failed to deserialize message");
            return msg;
        }
    }
}
