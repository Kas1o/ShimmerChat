namespace ShimmerChatLib.Generation;

/// <summary>决策模型共享证据的取值方式。</summary>
public enum DecisionInputSourceMode
{
    /// <summary>按顺序拼接本轮全部上下文片段（含角色标记与 system / tool_result）。</summary>
    FullConversation = 0,

    /// <summary>只取一条用户输入消息；具体取法由 <see cref="DecisionInputSource.UserInputLastMessageOnly"/> 决定。</summary>
    UserInput = 1,

    /// <summary>执行用户提供的 C# 表达式，返回值作为决策输入文本。</summary>
    CustomCode = 2
}

/// <summary>
/// 决策类前生成节点共享的输入来源配置。节点直接继承本类，属性会平铺到节点负载里，
/// 不使用嵌套配置对象：节点树序列化白名单只认识节点与包装器类型，嵌套配置对象会被
/// TypeNameHandling 写入 $type 后拒绝反序列化。
/// </summary>
public class DecisionInputSource
{
    [NodeProperty("prop.decision.input_source.mode", HintKey = "prop.decision.input_source.mode.hint", Order = 101)]
    public DecisionInputSourceMode Mode { get; set; } = DecisionInputSourceMode.FullConversation;

    /// <summary>
    /// 仅 <see cref="DecisionInputSourceMode.UserInput"/> 生效：
    /// true = 只取本轮最后一条上下文片段，且它必须是用户消息；
    /// false = 向前找最后一条用户消息（中间可以有 assistant / system 等片段）。
    /// </summary>
    [NodeProperty("prop.decision.input_source.user_input_last_message_only",
        HintKey = "prop.decision.input_source.user_input_last_message_only.hint", Order = 102)]
    public bool UserInputLastMessageOnly { get; set; } = true;

    /// <summary>仅自定义代码模式生效。最终表达式必须返回 string。</summary>
    [NodeProperty("prop.decision.input_source.custom_code",
        HintKey = "prop.decision.input_source.custom_code.hint", MultiLine = true, Order = 103)]
    public string CustomCode { get; set; } = "";

    /// <summary>自定义代码的额外 using，使用逗号、分号或换行分隔。</summary>
    [NodeProperty("prop.decision.input_source.custom_usings",
        HintKey = "prop.decision.input_source.custom_usings.hint", Order = 104)]
    public string CustomUsings { get; set; } = "";

    /// <summary>
    /// 仅 FullConversation 生效：是否用 Scriban 模板生成共享输入。默认关闭，
    /// 旧配置仍使用内置的角色标签拼接。
    /// </summary>
    [NodeProperty("prop.decision.input_source.use_scriban",
        HintKey = "prop.decision.input_source.use_scriban.hint", Order = 105)]
    public bool UseScriban { get; set; }

    /// <summary>
    /// FullConversation 的 Scriban 模板。可用变量：conversation（旧的完整文本）、
    /// fragments（index / role / content）、count。
    /// </summary>
    [NodeProperty("prop.decision.input_source.template",
        HintKey = "prop.decision.input_source.template.hint", MultiLine = true, Order = 106)]
    public string Template { get; set; } = "{{ conversation }}";
}

/// <summary>输入来源解析结果；失败带稳定错误码与可读消息，不返回空字符串冒充成功。</summary>
public sealed record DecisionInputResolution
{
    public bool Success { get; init; }
    public string? Input { get; init; }
    public string? Code { get; init; }
    public string? Message { get; init; }
    public string? Details { get; init; }

    public static DecisionInputResolution Ok(string input)
        => new() { Success = true, Input = input };

    public static DecisionInputResolution Failure(string code, string message, string? details = null)
        => new() { Success = false, Code = code, Message = message, Details = details };
}

/// <summary>
/// 解释 <see cref="DecisionInputSource"/> 的服务边界。实现位于内置插件，节点通过它读取
/// 本轮已经构建好的上下文片段或执行自定义代码。
/// </summary>
public interface IDecisionInputResolver
{
    Task<DecisionInputResolution> ResolveAsync(
        DecisionInputSource source,
        PreNodeExecutionContext context,
        CancellationToken cancellationToken = default);
}
