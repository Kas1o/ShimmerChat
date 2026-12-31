using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using ShimmerChatLib;
using ShimmerChatLib.Interface;
using ShimmerChatLib.Storage;

namespace ShimmerChat.Singletons
{
    public class FileMessageStoreService : IMessageStoreService
    {
        private readonly string _root;
        private readonly ILogger<FileMessageStoreService>? _logger;

        public string RootPath => _root;

        public FileMessageStoreService() : this(DataPaths.Current.LocalChatMessageDirectory, null)
        {
        }

        /// <summary>指定根目录（测试用）。</summary>
        public FileMessageStoreService(string root, ILogger<FileMessageStoreService>? logger = null)
        {
            _root = root;
            _logger = logger;
            if (!Directory.Exists(_root))
                Directory.CreateDirectory(_root);
        }

        public void InsertMessage(Guid chatGuid, Message message)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message insert");
            if (message.Id == Guid.Empty)
                message.Id = Guid.NewGuid();

            var chatDir = GetChatDir(chatGuid);
            SaveMessageFile(chatDir, message);
        }

        public void UpdateMessage(Guid chatGuid, Message message)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message update");
            var chatDir = GetChatDir(chatGuid);
            var msgPath = GetMessagePath(chatDir, message.Id);
            if (File.Exists(msgPath))
                SaveMessageFile(chatDir, message);
            else
                InsertMessage(chatGuid, message);
        }

        public void DeleteMessage(Guid chatGuid, Message message)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message delete");
            var chatDir = GetChatDir(chatGuid);
            var msgPath = GetMessagePath(chatDir, message.Id);
            if (File.Exists(msgPath))
                File.Delete(msgPath);
        }

        public Message? GetMessage(Guid chatGuid, Guid messageGuid)
        {
            var chatDir = GetChatDir(chatGuid);
            var msgPath = GetMessagePath(chatDir, messageGuid);
            if (!File.Exists(msgPath))
                return null;

            var json = File.ReadAllText(msgPath);
            return DeserializeMessage(json);
        }

        public List<Message> GetMessages(Guid chatGuid, int skip, int take)
        {
            var chatDir = GetChatDir(chatGuid);
            var fileNames = Directory.GetFiles(chatDir, "*.json")
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrEmpty(name)
                    && !string.Equals(name, "_order.json", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(Path.GetFileNameWithoutExtension(name), out _))
                .OrderBy(name => name, StringComparer.Ordinal)
                .Skip(skip)
                .Take(take)
                .ToList();

            var messages = new List<Message>();
            foreach (var fileName in fileNames)
            {
                var msgPath = Path.Combine(chatDir, fileName!);
                var json = File.ReadAllText(msgPath);
                var msg = DeserializeMessage(json);
                if (msg != null)
                    messages.Add(msg);
            }
            return messages;
        }

        public int GetMessageCount(Guid chatGuid)
        {
            var chatDir = GetChatDir(chatGuid);
            if (!Directory.Exists(chatDir))
                return 0;

            return Directory.GetFiles(chatDir, "*.json")
                .Count(path =>
                {
                    var name = Path.GetFileName(path);
                    return !string.Equals(name, "_order.json", StringComparison.OrdinalIgnoreCase)
                        && Guid.TryParse(Path.GetFileNameWithoutExtension(name), out _);
                });
        }

        public void DeleteAllMessages(Guid chatGuid)
        {
            ChatWriteCoordinator.ThrowIfStaleAmbient(chatGuid, "message delete-all");
            var chatDir = GetChatDir(chatGuid);
            if (Directory.Exists(chatDir))
            {
                Directory.Delete(chatDir, true);
            }
        }

        public IEnumerable<Guid> GetAllChatGuids()
        {
            if (!Directory.Exists(_root))
                yield break;

            foreach (var dir in Directory.GetDirectories(_root))
            {
                if (Guid.TryParse(Path.GetFileName(dir), out var guid))
                    yield return guid;
            }
        }

        private string GetChatDir(Guid chatGuid)
        {
            var dir = Path.Combine(_root, chatGuid.ToString());
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            return dir;
        }

        private static string GetMessagePath(string chatDir, Guid messageGuid)
        {
            return Path.Combine(chatDir, $"{messageGuid}.json");
        }

        private void SaveMessageFile(string chatDir, Message message)
        {
            var msgPath = Path.Combine(chatDir, $"{message.Id}.json");
            var json = JsonConvert.SerializeObject(message, Formatting.Indented);
            var normalized = UnicodeText.ReplaceUnpairedSurrogates(json, out var replaced);
            if (replaced > 0)
            {
                _logger?.LogWarning(
                    "[FileMessageStore] Message {MessageId} contained {Count} unpaired UTF-16 surrogate(s) " +
                    "in its serialized payload; replaced with U+FFFD before writing {Path}.",
                    message.Id, replaced, msgPath);
                json = normalized;
            }
            File.WriteAllText(msgPath, json);
        }

        private static Message DeserializeMessage(string json)
        {
            var msg = JsonConvert.DeserializeObject<Message>(json)
                ?? throw new InvalidOperationException("Failed to deserialize message");
            return msg;
        }
    }
}
