using ShimmerChatLib.Interface;

namespace ShimmerChatLib.Generation
{
    /// <summary>
    /// 生成环境视图：核心宿主服务、Chat/Agent，以及 <see cref="GenerationContext"/>。
    /// <para>
    /// 能力集、环境描述符与生成级资源的所有者是 <see cref="Context"/>；
    /// 本类的 <see cref="Capabilities"/> / <see cref="Environment"/> / <see cref="Resources"/>
    /// 只是兼容代理。不要在本类上新增第二份能力存储。
    /// </para>
    /// </summary>
    public class PersistentEnv
    {
        public required IKVDataService KVData { get; init; }
        public required IToolRegistry ToolRegistry { get; init; }
        public required IPreGenerationNodeSerializer Serializer { get; init; }
        public required ILocService LocService { get; init; }
        public required IDebugOutputService DebugOutput { get; init; }
        /// <summary>
        /// 后生成管线管理器，用于对 LLM 响应进行后处理变换。
        /// 节点可通过此字段在执行完 ToolCallLoop 后调用 Post-Generation 管线。
        /// </summary>
        public IPostGenerationManagerService? PostGenerationManager { get; init; }

        /// <summary>
        /// 当前对话对象。与 UI 层共享同一实例，修改即生效。
        /// </summary>
        public required Chat Chat { get; init; }

        /// <summary>
        /// 消息持久化服务。节点直接操作 <see cref="Chat"/> 时用它在写库；
        /// null 表示当前会话不落库（如 SubAgent 的虚拟会话），节点只应改内存。
        /// </summary>
        public IMessageStoreService? MessageStore { get; init; }

        /// <summary>
        /// 当前 Agent 对象。
        /// </summary>
        public required Agent Agent { get; init; }

        /// <summary>
        /// 图像附件解析服务。消息里的图像附件只有经过它才能变成请求可用的 Base64
        /// （SharperLLM 侧不读文件），因此注入历史消息的节点依赖此字段。
        /// </summary>
        public IImageAttachmentService? ImageAttachments { get; init; }

        /// <summary>
        /// 旧版工具 ↔ 用户交互通道，仅为兼容保留。只有用户来源且环境提供
        /// <see cref="IUserInteractionCapability"/> 时才非 null；Provider/子代理环境为 null。
        /// 新工具必须使用 <see cref="Capabilities"/>，不要据此判断交互是否可用。
        /// </summary>
        public IToolInteractionService? Interactions { get; init; }

        /// <summary>
        /// 嵌入式向量存储。为 null 表示当前宿主未提供，需要向量的节点/工具必须明确失败。
        /// </summary>
        public IVectorStoreService? VectorStore { get; init; }

        /// <summary>
        /// 生成级上下文：能力集、描述符、资源的唯一所有者。
        /// 由 <c>GenerationManagerV2</c> 按生成构造一次，跨轮次复用。
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public GenerationContext Context { get; init; } = GenerationContext.CreateEmpty();

        /// <summary>能力集的只读视图；所有者是 <see cref="Context"/>，不是 PersistentEnv。</summary>
        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public EnvironmentCapabilities Capabilities => Context.Capabilities;

        /// <summary>当前环境的来源描述；所有者是 <see cref="Context"/>。</summary>
        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public GenerationEnvironmentDescriptor Environment => Context.Descriptor;

        /// <summary>
        /// 生成作用域的资源袋（只读代理，所有者是 <see cref="Context"/>）。
        /// 节点用它登记需要在本次生成结束时释放的资源（如本地进程句柄、HTTP 会话）。
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public GenerationResourceBag Resources => Context.Resources;

        /// <summary>从 Chat 实例派生</summary>
        public Guid ChatGuid => Chat.Guid;

        /// <summary>
        /// 宿主服务提供者（可选）。节点需要宿主级服务（如 ILoggerFactory）时使用。
        /// 事件型生成等场景可能为 null，节点必须容忍 null 并降级为无日志运行。
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public IServiceProvider? Services { get; init; }

        /// <summary>从 Agent 实例派生</summary>
        public Guid AgentGuid => Agent.Guid;
    }
}
