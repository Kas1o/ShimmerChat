using SharperLLM.Util;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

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

	public class Message
	{
        public Guid Id { get; set; } = Guid.NewGuid();

        [JsonProperty]
        private List<ChatMessage> _versions = new List<ChatMessage>();
        
        [JsonProperty]
        private int _currentVersionIndex = 0;
        
        // 为了兼容旧版本，保留原始message属性的访问方式
        [JsonIgnore]
        public ChatMessage message
        {
            get => CurrentVersion;
            set
            {
                // 如果是首次设置，添加到版本列表
                if (_versions.Count == 0)
                {
                    _versions.Add(value);
                    _currentVersionIndex = 0;
                }
                else
                {
                    // 替换当前版本
                    string oldContent = CurrentVersion?.Content ?? string.Empty;
                    _versions[_currentVersionIndex] = value;

                    // 如果内容发生变化，触发事件
                    if (oldContent != value?.Content && ContentChanged != null)
                    {
                        ContentChanged(this, EventArgs.Empty);
                    }
                }
            }
        }
        
        // 版本管理相关属性
        [JsonIgnore]
        public IReadOnlyList<ChatMessage> Versions => _versions.AsReadOnly();

        [JsonIgnore]
        public int CurrentVersionIndex
        {
            get => _currentVersionIndex;
            set
            {
                if (_versions != null && _versions.Count > 0 && value >= 0 && value < _versions.Count)
                {
                    _currentVersionIndex = value;
                    if (VersionChanged != null)
                    {
                        VersionChanged(this, EventArgs.Empty);
                    }
                }
            }
        }
        
        [JsonIgnore]
        public ChatMessage CurrentVersion 
        { 
            get 
            { 
                if (_versions.Count == 0) return null;
                return _versions[_currentVersionIndex]; 
            }
        }
        
        public required DateTime timestamp { get; set; } // The timestamp of the message (仅用于展示，不参与排序)
        public required string sender { get; set; } // The sender of the message

        /// <summary>
        /// 会话内顺序号。由 <see cref="Chat"/> 分配，保证唯一且等于消息在 <see cref="Chat.Messages"/> 中的索引；
        /// -1 表示尚未分配（2.2 之前写入的老数据）。
        /// 持久化后 store 按此字段排序，<see cref="timestamp"/> 不再承担排序职责。
        /// </summary>
        public long Order { get; set; } = -1;

        /// <summary>
        /// 消息携带的图像附件（与版本无关：重新生成、切换版本都保留）。
        /// 存储方式由 <c>IImageAttachmentService</c> 决定，可能是内联 Base64 或文件名引用。
        /// </summary>
        public List<MessageImage>? Images { get; set; } = null;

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
                if (GenerationStateChanged != null)
                {
                    GenerationStateChanged(this, EventArgs.Empty);
                }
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
                // 设置时转换为新状态
                if (value)
                {
                    // 如果原来是 Completed，设为 Generating；否则保持 Regenerating
                    if (_generationState == MessageGenerationState.Completed)
                    {
                        GenerationState = MessageGenerationState.Generating;
                    }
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
        
        // 添加版本管理方法
        public void AddVersion(ChatMessage newVersion)
        {
            _versions.Add(newVersion);
            _currentVersionIndex = _versions.Count - 1; // 切换到新版本
            
            if (VersionChanged != null)
            {
                VersionChanged(this, EventArgs.Empty);
            }
        }
        
        public void SwitchToVersion(int index)
        {
            if (index >= 0 && index < _versions.Count)
            {
                _currentVersionIndex = index;
                
                if (VersionChanged != null)
                {
                    VersionChanged(this, EventArgs.Empty);
                }
            }
        }
        
        public void RemoveVersion(int index)
        {
            if (_versions.Count <= 1) return; // 至少保留一个版本
            
            if (index >= 0 && index < _versions.Count)
            {
                _versions.RemoveAt(index);
                
                // 如果删除的是当前版本或之前的版本，调整索引
                if (index <= _currentVersionIndex)
                {
                    _currentVersionIndex = Math.Max(0, _currentVersionIndex - 1);
                }
                
                if (VersionChanged != null)
                {
                    VersionChanged(this, EventArgs.Empty);
                }
            }
        }
        
        [JsonIgnore]
        public bool HasMultipleVersions => _versions.Count > 1;
        
        // 内容变化事件
        public event EventHandler ContentChanged;

        // 生成状态变化事件（替代 StreamingStateChanged）
        public event EventHandler GenerationStateChanged;

        // 为了向后兼容，保留 StreamingStateChanged 事件
        public event EventHandler StreamingStateChanged
        {
            add => GenerationStateChanged += value;
            remove => GenerationStateChanged -= value;
        }

        // 版本变化事件
        public event EventHandler VersionChanged;
        
        // 反序列化兼容性处理 - 构造函数
        [JsonConstructor]
        public Message()
        {
            // 确保在反序列化时初始化列表
            if (_versions == null)
            {
                _versions = new List<ChatMessage>();
            }
            
            // 如果版本列表为空，说明可能是从旧格式反序列化的，需要特殊处理
            if (_versions.Count == 0)
            {
                // 对于旧格式，我们会将message属性的内容作为初始版本
                // 这个逻辑会在对象完全反序列化后处理
            }
        }
	}
}
