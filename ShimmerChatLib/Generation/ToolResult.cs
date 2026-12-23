namespace ShimmerChatLib.Generation
{
    /// <summary>
    /// 工具执行结果形态。只有两种：预期内的成功，和预期内的失败。
    /// 意外（编程错误、未处理异常）走异常，由节点统一捕获并记录；
    /// "等待用户"不是结果形态——它是工具内部的一次有界等待，见 <see cref="Interface.IToolInteractionService"/>。
    /// </summary>
    public enum ToolResultStatus
    {
        /// <summary>执行完成。模型看到 <see cref="ToolResult.Content"/>。</summary>
        Completed = 0,

        /// <summary>执行失败（参数非法、服务不可用等预期内错误）。</summary>
        Failed = 1,

        /// <summary>
        /// 执行被挂起（子代理 Consume 交互）。不是最终结果：执行节点必须把
        /// <see cref="ToolResult.Suspension"/> 交给宿主，由父 Agent 回答后恢复。
        /// 只有支持 continuation 的子代理 loop 能消费它；其他边界必须显式拒绝。
        /// </summary>
        Suspended = 2
    }

    /// <summary>
    /// 工具执行结果。<see cref="ToolResultStatus.Failed"/> 必须带可追踪的错误码，
    /// 与节点层的 <see cref="NodeResult"/> 语义保持一致。
    /// </summary>
    public sealed class ToolResult
    {
        public required ToolResultStatus Status { get; init; }

        /// <summary>写进 tool_result 的文本（<see cref="ToolResultStatus.Completed"/> 时有意义，允许为空串）。</summary>
        public string? Content { get; init; }

        /// <summary>
        /// 随工具结果一起返回、需要模型在下一轮"看到"的图像（与文本同一条 tool_result 消息）。
        /// 执行节点会把它写到消息的 <c>Message.Images</c>，构建请求时再解析成多模态内容块；
        /// 只返回链接不会让模型真正看到图像，因此能产出图像的工具应同时填充这里。
        /// </summary>
        public IReadOnlyList<MessageImage>? Images { get; init; }

        /// <summary>失败错误码（<see cref="ToolErrorCodes"/> 中的常量）。</summary>
        public string? ErrorCode { get; init; }

        /// <summary>失败的用户/模型可读信息。</summary>
        public string? ErrorMessage { get; init; }

        /// <summary>失败的技术细节，由节点写进 DebugOutput，不塞给模型。</summary>
        public string? Details { get; init; }

        /// <summary>
        /// 挂起控制信号（仅 <see cref="ToolResultStatus.Suspended"/> 时有值）。
        /// 它不写进对话；执行节点把子代理 loop 停下并交给父 Agent。
        /// </summary>
        public ToolSuspension? Suspension { get; init; }

        public static ToolResult Ok(string? content = null, IReadOnlyList<MessageImage>? images = null) => new()
        {
            Status = ToolResultStatus.Completed,
            Content = content ?? string.Empty,
            Images = images is { Count: > 0 } ? images : null
        };

        public static ToolResult Fail(string code, string message, string? details = null) => new()
        {
            Status = ToolResultStatus.Failed,
            ErrorCode = code,
            ErrorMessage = message,
            Details = details
        };

        /// <summary>创建挂起结果。只允许可挂起工具在支持 continuation 的子代理 loop 中返回。</summary>
        public static ToolResult Suspend(ToolSuspension suspension) => new()
        {
            Status = ToolResultStatus.Suspended,
            Content = string.Empty,
            Suspension = suspension ?? throw new ArgumentNullException(nameof(suspension))
        };
    }

    /// <summary>
    /// 工具错误码。统一 TOOL_ 前缀，便于在 DebugOutput 里检索。
    /// </summary>
    public static class ToolErrorCodes
    {
        /// <summary>参数缺失 / 类型不符 / JSON 无法解析。</summary>
        public const string InvalidArguments = "TOOL_INVALID_ARGUMENTS";

        /// <summary>当前上下文无法展示交互界面（如子代理虚拟会话）。</summary>
        public const string InteractionUnavailable = "TOOL_INTERACTION_UNAVAILABLE";

        /// <summary>本轮交互次数超过上限，防止模型循环提问。</summary>
        public const string InteractionLimitReached = "TOOL_INTERACTION_LIMIT";

        /// <summary>工具依赖的外部服务返回失败。</summary>
        public const string ServiceError = "TOOL_SERVICE_ERROR";

        /// <summary>工具自身设置的执行超时到期（如 Shell 命令超时）。不是调用方取消。</summary>
        public const string Timeout = "TOOL_TIMEOUT";

        /// <summary>工具声明的配置不可用。</summary>
        public const string ConfigInvalid = "TOOL_CONFIG_INVALID";

        /// <summary>工具产生的结果无法写入预期的存储位置（如生成图像落盘失败）。</summary>
        public const string OutputWriteFailed = "TOOL_OUTPUT_WRITE_FAILED";

        /// <summary>工具要访问的文件或资源被访问策略拒绝。</summary>
        public const string AccessDenied = "TOOL_ACCESS_DENIED";

        /// <summary>工具执行的动态代码存在编译错误（语法、缺少引用或类型不匹配）。</summary>
        public const string CodeCompilationError = "TOOL_CODE_COMPILATION_ERROR";

        /// <summary>动态代码在运行期抛出未处理异常，或违反了代码工具的调用约束。</summary>
        public const string CodeExecutionError = "TOOL_CODE_EXECUTION_ERROR";

        /// <summary>代码工具被配置为不输出图像，却尝试附加图像。</summary>
        public const string ImageOutputDisabled = "TOOL_IMAGE_OUTPUT_DISABLED";

        /// <summary>操作目标不存在：按 Id 寻址的对象（Agent / 预设）或按路径寻址的文件 / 目录。</summary>
        public const string TargetNotFound = "TOOL_TARGET_NOT_FOUND";

        /// <summary>操作目标受系统管理（如 "__default__" 预设），拒绝修改或删除。</summary>
        public const string ProtectedTarget = "TOOL_PROTECTED_TARGET";

        /// <summary>传入的节点树 JSON 未通过对应管线序列化器的白名单校验。</summary>
        public const string TreeJsonInvalid = "TOOL_TREE_JSON_INVALID";

        /// <summary>工具依赖的宿主服务（节点目录、序列化器、界面注册表等）在当前上下文不可用。</summary>
        public const string HostServiceUnavailable = "TOOL_HOST_SERVICE_UNAVAILABLE";

        /// <summary>
        /// 当前执行边界不能挂起（多工具调用同轮、CodeAct 脚本、非 subagent_call 路径）。
        /// 必须显式失败，不能把 Suspended 当成功或静默丢弃。
        /// </summary>
        public const string SuspensionUnsupported = "TOOL_SUSPENSION_UNSUPPORTED";
    }
}
