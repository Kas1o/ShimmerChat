using SharperLLM.API;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.CSharpScripting
{
    /// <summary>
    /// 前生成 C# 节点的 globals。脚本读写的是本轮真实环境引用：
    /// <see cref="Fragments"/>、<see cref="Tools"/> 与 <see cref="SharedState"/> 的修改
    /// 会立即作用于后续节点，不提供快照或回滚。
    /// <para>
    /// <b>安全边界</b>：脚本在宿主进程内以全权限执行，没有沙箱；只应在可信生成树中使用。
    /// 取消是协作式的：Roslyn 无法中断同步死循环，长任务必须自行检查 <see cref="Ct"/>。
    /// </para>
    /// </summary>
    public sealed class PreGenerationScriptGlobals
    {
        private readonly PreGenerationEnv _env;

        public PreGenerationScriptGlobals(
            PreGenerationEnv env,
            CancellationToken ct,
            string? nodeId = null,
            string? nodeName = null)
        {
            _env = env;
            Ct = ct;
            NodeId = nodeId;
            NodeName = nodeName;
        }

        /// <summary>本轮完整的前生成环境。</summary>
        public PreGenerationEnv Env => _env;

        /// <summary>本轮瞬态环境（每次生成重建）。</summary>
        public TransientEnv Transient => _env.Transient;

        /// <summary>跨生成持久环境与服务入口。</summary>
        public PersistentEnv Persistent => _env.Persistent;

        /// <summary>本轮已构建的上下文片段，可直接增删改。</summary>
        public List<ContextSegment> Fragments => Transient.Fragments;

        /// <summary>本轮工具列表，可直接增删改。</summary>
        public List<IToolV2> Tools => Transient.Tools;

        /// <summary>本轮节点间共享状态，可直接读写。</summary>
        public Dictionary<string, object> SharedState => Transient.SharedState;

        /// <summary>本轮选定的 API 设置；尚未选择时为 null。</summary>
        public APISetting? Api
        {
            get => Transient.API;
            set => Transient.API = value;
        }

        public Chat Chat => Persistent.Chat;

        public Agent Agent => Persistent.Agent;

        public IKVDataService KVData => Persistent.KVData;

        /// <summary>本轮取消令牌；异步调用与长循环都应使用它。</summary>
        public CancellationToken Ct { get; }

        /// <summary>当前执行节点的包装器 Id（未通过包装器直接调用节点时为 null）。</summary>
        public string? NodeId { get; }

        /// <summary>当前执行节点的显示名（未通过包装器直接调用节点时为 null）。</summary>
        public string? NodeName { get; }
    }

    /// <summary>
    /// 后生成 C# 节点的 globals。脚本通过属性读写本轮 <see cref="PostGenerationEnv"/> 的
    /// 真实状态，因此修改会直接影响提交结果与循环控制；没有快照或回滚。
    /// <para>
    /// <b>安全边界</b>：脚本在宿主进程内以全权限执行，没有沙箱；只应在可信生成树中使用。
    /// 取消是协作式的：Roslyn 无法中断同步死循环，长任务必须自行检查 <see cref="Ct"/>。
    /// </para>
    /// </summary>
    public sealed class PostGenerationScriptGlobals
    {
        private readonly PostGenerationEnv _env;

        public PostGenerationScriptGlobals(PostGenerationEnv env, CancellationToken ct)
        {
            _env = env;
            Ct = ct;
        }

        /// <summary>本轮完整的后生成环境。</summary>
        public PostGenerationEnv Env => _env;

        /// <summary>跨轮持久环境与服务入口。</summary>
        public PersistentEnv Persistent => _env.Persistent;

        /// <summary>本轮权威响应文本；修改会在提交阶段覆盖响应消息正文。</summary>
        public string ResponseText
        {
            get => _env.ResponseText;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                _env.ResponseText = value;
            }
        }

        /// <summary>本轮完整响应消息；整体赋值等价于调用 <see cref="SetResponse"/>。</summary>
        public ChatMessage ResponseMessage
        {
            get => _env.ResponseMessage;
            set => SetResponse(value);
        }

        /// <summary>整体替换本轮响应消息（含 toolCalls / thinking 等字段）。</summary>
        public void SetResponse(ChatMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);
            _env.SetResponse(message);
        }

        /// <summary>前生成管线构建的上下文片段（只读参考）。</summary>
        public IReadOnlyList<ContextSegment> PreFragments => _env.PreFragments;

        /// <summary>本轮可用工具（只读参考；需要增删时通过前置管线或直接访问 Env）。</summary>
        public IReadOnlyList<IToolV2> Tools => _env.Tools;

        /// <summary>节点间共享状态（跨轮复用），可直接读写。</summary>
        public Dictionary<string, object> SharedState => _env.SharedState;

        /// <summary>本轮 assistant 的 Message 活对象；可能为 null。</summary>
        public Message? CurrentMessage => _env.CurrentMessage;

        /// <summary>消息持久化服务；null 表示虚拟会话，不落库。</summary>
        public IMessageStoreService? MessageStore => _env.MessageStore;

        /// <summary>本轮序号（0-based）。</summary>
        public int RoundIndex => _env.RoundIndex;

        /// <summary>循环控制意图；整棵后处理树执行完后由宿主应用。</summary>
        public PostLoopDirective LoopDirective
        {
            get => _env.LoopDirective;
            set => _env.LoopDirective = value;
        }

        /// <summary>标记本轮 toolCalls 已被脚本接管；仅当脚本确实处理了全部调用时才能置 true。</summary>
        public bool ToolCallsHandled
        {
            get => _env.ToolCallsHandled;
            set => _env.ToolCallsHandled = value;
        }

        /// <summary>标记脚本改动过 Chat；宿主据此滚动与刷新。</summary>
        public bool ChatMutated
        {
            get => _env.ChatMutated;
            set => _env.ChatMutated = value;
        }

        public Chat Chat => Persistent.Chat;

        public Agent Agent => Persistent.Agent;

        public IKVDataService KVData => Persistent.KVData;

        /// <summary>本轮取消令牌；异步调用与长循环都应使用它。</summary>
        public CancellationToken Ct { get; }
    }
}
