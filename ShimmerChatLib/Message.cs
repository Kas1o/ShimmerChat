using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using SharperLLM.API;
using SharperLLM.Util;

namespace ShimmerChatLib
{
    /// <summary>
    /// 消息生成状态
    /// </summary>
    public enum MessageGenerationState
    {
        /// <summary>消息已完成生成</summary>
        Completed,
        /// <summary>消息正在首次生成中</summary>
        Generating,
        /// <summary>消息正在重新生成中（清空旧内容）</summary>
        Regenerating,
        /// <summary>LLM 响应已返回，正在执行后生成管线</summary>
        PostProcessing
    }

    /// <summary>
    /// 本轮生成最近一次发生变更的目标区域，供对话界面把生成动画放在真正更新的位置，
    /// 而不是固定显示在某个正文区里。
    /// </summary>
    public enum MessageGenerationTarget
    {
        /// <summary>尚未收到首个增量，或当前没有可归属的变更目标</summary>
        None,
        /// <summary>思维链（thinking）正在更新</summary>
        Thinking,
        /// <summary>正文内容正在更新</summary>
        Content,
        /// <summary>工具调用（toolCalls）正在更新</summary>
        ToolCall
    }

    /// <summary>
    /// 对话树中的一个完整消息节点。Message 自身承载全部消息状态（内容、工具调用、图片附件、
    /// 元数据、生成状态）；节点之间以父子关系组成树，同一父节点下的有序子节点是同一位置的
    /// 不同分支。不再存在独立的 Version 对象或全局 Order。
    /// </summary>
    [JsonConverter(typeof(MessageJsonConverter))]
    public class Message
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>父节点 Id；根节点为 null。</summary>
        public Guid? ParentId { get; set; }

        /// <summary>有序子节点 Id。子节点是同一位置的不同分支，不是顺序后续消息。</summary>
        public List<Guid> Children { get; set; } = new();

        /// <summary>当前选中的子节点。Children 非空时指向其中一个子节点。</summary>
        public Guid? ActiveChildId { get; set; }

        public string Content
        {
            get => _content;
            set
            {
                var next = value ?? string.Empty;
                if (string.Equals(_content, next, StringComparison.Ordinal))
                    return;
                _content = next;
                ContentChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        private string _content = string.Empty;

        public string? Thinking { get; set; }
        public string? ApiMessageId { get; set; }
        public List<ToolCall>? ToolCalls { get; set; }
        public Dictionary<string, object>? CustomProperties { get; set; }
        public Dictionary<string, string>? ProviderData { get; set; }
        public Dictionary<string, object>? GenerationMetadata { get; set; }

        /// <summary>
        /// 消息携带的图像附件。节点拥有自己的附件列表；版本切换/分叉不会共享可变列表。
        /// 存储方式由 <c>IImageAttachmentService</c> 决定，可能是内联 Base64 或文件名引用。
        /// </summary>
        public List<MessageImage>? Images { get; set; }

        public required DateTime timestamp { get; set; } // The timestamp of the message (仅用于展示，不参与排序)
        public required string sender { get; set; } // The sender of the message

        private Dictionary<string, object> _metadata = new();

        /// <summary>
        /// 消息级持久化元数据，随消息一起写入 <see cref="Interface.IMessageStoreService"/>。
        /// 键与值由各功能自行约定；compact 系统使用 <c>ShimmerChatLib.Compaction.CompactMetadata</c> 读写。
        /// </summary>
        public Dictionary<string, object> Metadata
        {
            get => _metadata;
            set => _metadata = value ?? new Dictionary<string, object>();
        }

        // 生成状态属性（替代原来的 IsStreaming）
        private MessageGenerationState _generationState = MessageGenerationState.Completed;
        [JsonIgnore]
        public MessageGenerationState GenerationState
        {
            get => _generationState;
            set
            {
                _generationState = value;
                // 退出首次生成（完成 / 后处理 / 重新生成待首个增量）时清空目标，
                // 避免历史消息或后处理阶段残留上一次的动画目标。
                if (value != MessageGenerationState.Generating)
                    GenerationTarget = MessageGenerationTarget.None;
                GenerationStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// 当前生成目标（由生成会话在流式增量时更新）。非生成态时恒为 <see cref="MessageGenerationTarget.None"/>，
        /// 仅运行时使用，不持久化。
        /// </summary>
        [JsonIgnore]
        public MessageGenerationTarget GenerationTarget { get; set; } = MessageGenerationTarget.None;

        // 为了向后兼容，保留 IsStreaming 属性
        [JsonIgnore]
        public bool IsStreaming
        {
            get => _generationState == MessageGenerationState.Generating || _generationState == MessageGenerationState.Regenerating || _generationState == MessageGenerationState.PostProcessing;
            set
            {
                if (value)
                {
                    if (_generationState == MessageGenerationState.Completed)
                        GenerationState = MessageGenerationState.Generating;
                }
                else
                {
                    GenerationState = MessageGenerationState.Completed;
                }
            }
        }

        /// <summary>
        /// 检查消息是否正在生成中（包括首次生成和重新生成）
        /// </summary>
        [JsonIgnore]
        public bool IsGenerating => _generationState == MessageGenerationState.Generating || _generationState == MessageGenerationState.Regenerating || _generationState == MessageGenerationState.PostProcessing;

        /// <summary>
        /// 检查消息是否正在重新生成中
        /// </summary>
        [JsonIgnore]
        public bool IsRegenerating => _generationState == MessageGenerationState.Regenerating;

        /// <summary>
        /// 标记此消息是否使用继续功能（prefix continuation）
        /// </summary>
        [JsonIgnore]
        public bool IsContinuation { get; set; } = false;

        // 内容变化事件
        public event EventHandler? ContentChanged;

        // 生成状态变化事件（替代 StreamingStateChanged）
        public event EventHandler? GenerationStateChanged;

        // 为了向后兼容，保留 StreamingStateChanged 事件
        public event EventHandler StreamingStateChanged
        {
            add => GenerationStateChanged += value;
            remove => GenerationStateChanged -= value;
        }

        /// <summary>把节点内容复制为请求侧的 ChatMessage。</summary>
        public ChatMessage ToChatMessage(IEnumerable<ChatImage>? images = null)
        {
            return new ChatMessage
            {
                Content = Content,
                thinking = Thinking,
                id = ApiMessageId,
                toolCalls = CloneToolCalls(ToolCalls),
                Images = images?.Select(image => (ChatImage)image.Clone()).ToList(),
                CustomProperties = CustomProperties == null ? null : new Dictionary<string, object>(CustomProperties),
                ProviderData = ProviderData == null ? null : new Dictionary<string, string>(ProviderData),
                GenerationMetadata = GenerationMetadata == null ? null : new Dictionary<string, object>(GenerationMetadata)
            };
        }

        /// <summary>把请求侧 ChatMessage 的字段复制进节点；图片附件默认不覆盖节点已有附件。</summary>
        public void ApplyChatMessage(ChatMessage message, bool replaceImages = false)
        {
            ArgumentNullException.ThrowIfNull(message);
            Content = message.Content ?? string.Empty;
            Thinking = message.thinking;
            ApiMessageId = message.id;
            ToolCalls = CloneToolCalls(message.toolCalls);
            CustomProperties = message.CustomProperties == null ? null : new Dictionary<string, object>(message.CustomProperties);
            ProviderData = message.ProviderData == null ? null : new Dictionary<string, string>(message.ProviderData);
            GenerationMetadata = message.GenerationMetadata == null ? null : new Dictionary<string, object>(message.GenerationMetadata);
            if (replaceImages)
            {
                Images = message.Images is { Count: > 0 }
                    ? message.Images.Select(image => MessageImage.FromBase64(image.Base64, image.MimeType)).ToList()
                    : null;
            }
        }

        /// <summary>复制节点的完整消息状态（不复制父子关系），用于虚拟会话等隔离副本。</summary>
        public Message CloneNode(bool preserveId = true)
        {
            return new Message
            {
                Id = preserveId ? Id : Guid.NewGuid(),
                sender = sender,
                timestamp = timestamp,
                Content = Content,
                Thinking = Thinking,
                ApiMessageId = ApiMessageId,
                ToolCalls = CloneToolCalls(ToolCalls),
                Images = Images?.Select(image => new MessageImage
                {
                    MimeType = image.MimeType,
                    Base64 = image.Base64,
                    FileName = image.FileName
                }).ToList(),
                CustomProperties = CustomProperties == null ? null : new Dictionary<string, object>(CustomProperties),
                ProviderData = ProviderData == null ? null : new Dictionary<string, string>(ProviderData),
                GenerationMetadata = GenerationMetadata == null ? null : new Dictionary<string, object>(GenerationMetadata),
                Metadata = new Dictionary<string, object>(Metadata),
                GenerationState = GenerationState
            };
        }

        private static List<ToolCall>? CloneToolCalls(List<ToolCall>? calls)
            => calls?.Select(call => new ToolCall
            {
                name = call.name,
                id = call.id,
                arguments = call.arguments,
                index = call.index
            }).ToList();

        // ---- 旧数据迁移辅助字段：只用于读取旧 JSON，不参与新格式序列化 ----
        [JsonIgnore]
        internal List<ChatMessage>? LegacyVersions { get; set; }

        [JsonIgnore]
        internal int LegacyCurrentVersionIndex { get; set; }

        [JsonIgnore]
        internal long LegacyOrder { get; set; } = -1;

        [JsonIgnore]
        internal bool IsLegacyFormat => LegacyVersions != null || LegacyOrder >= 0;

        internal void ClearLegacyFormat()
        {
            LegacyVersions = null;
            LegacyCurrentVersionIndex = 0;
            LegacyOrder = -1;
        }

        /// <summary>
        /// 把消息自身的文本字段规范为合法 UTF-16，返回替换的未配对代理项数量。
        /// 持久化前调用：LiteDB 的 BSON 编码使用严格 UTF-8，未配对代理项会让整条消息写入失败。
        /// 嵌套容器中的文本由存储层的 JSON 防护兜底，这里只处理 Message 直接持有的字段。
        /// </summary>
        internal int NormalizeInvalidUnicode()
        {
            int replaced = 0;

            Content = Normalize(Content, ref replaced);
            Thinking = NormalizeNullable(Thinking, ref replaced);
            ApiMessageId = NormalizeNullable(ApiMessageId, ref replaced);

            if (ToolCalls != null)
            {
                foreach (var call in ToolCalls)
                {
                    call.name = Normalize(call.name, ref replaced);
                    call.id = Normalize(call.id, ref replaced);
                    if (call.arguments != null)
                        call.arguments = Normalize(call.arguments, ref replaced);
                }
            }

            if (ProviderData != null)
            {
                foreach (var key in ProviderData.Keys.ToList())
                {
                    var normalizedKey = Normalize(key, ref replaced);
                    var normalizedValue = Normalize(ProviderData[key], ref replaced);
                    if (!ReferenceEquals(normalizedKey, key))
                    {
                        ProviderData.Remove(key);
                        ProviderData[normalizedKey] = normalizedValue;
                    }
                    else if (!ReferenceEquals(normalizedValue, ProviderData[key]))
                    {
                        ProviderData[key] = normalizedValue;
                    }
                }
            }

            if (Images != null)
            {
                foreach (var image in Images)
                {
                    image.MimeType = Normalize(image.MimeType, ref replaced);
                    if (image.Base64 != null)
                        image.Base64 = Normalize(image.Base64, ref replaced);
                    if (image.FileName != null)
                        image.FileName = Normalize(image.FileName, ref replaced);
                }
            }

            var normalizedSender = Normalize(sender ?? string.Empty, ref replaced);
            if (!ReferenceEquals(normalizedSender, sender))
                sender = normalizedSender;

            return replaced;
        }

        private static string Normalize(string value, ref int replaced)
        {
            var normalized = UnicodeText.ReplaceUnpairedSurrogates(value, out var count);
            replaced += count;
            return normalized;
        }

        private static string? NormalizeNullable(string? value, ref int replaced)
        {
            if (value == null) return null;
            var normalized = UnicodeText.ReplaceUnpairedSurrogates(value, out var count);
            replaced += count;
            return normalized;
        }
    }
}
