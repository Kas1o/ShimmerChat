namespace ShimmerChatLib.Generation;

/// <summary>工具构造失败分类。节点据此决定是跳过（插件缺失）还是显式失败（配置/能力错误）。</summary>
public enum ToolCreateStatus
{
    Ok = 0,
    TypeNotFound = 1,
    NotAutoCreate = 2,
    CapabilityUnavailable = 3,
    CreateFailed = 4
}

/// <summary>
/// 工具构造结果。替代返回 <c>null</c> 的旧接口，让调用方能区分
/// 「类型不存在 / 未实现自动创建 / 能力缺失 / 构造异常」。
/// </summary>
public sealed record ToolCreateResult(
    ToolCreateStatus Status,
    IAutoCreateToolV2? Tool = null,
    CapabilityDescriptor? MissingCapability = null,
    Exception? Error = null)
{
    public bool Success => Status == ToolCreateStatus.Ok && Tool != null;

    public static ToolCreateResult Ok(IAutoCreateToolV2 tool) => new(ToolCreateStatus.Ok, tool);

    public static ToolCreateResult TypeNotFound(string typeName) => new(
        ToolCreateStatus.TypeNotFound,
        Error: new InvalidOperationException($"Tool type '{typeName}' was not found."));

    public static ToolCreateResult NotAutoCreate(Type type) => new(
        ToolCreateStatus.NotAutoCreate,
        Error: new InvalidOperationException($"'{type.FullName}' does not implement IAutoCreateToolV2."));

    public static ToolCreateResult CapabilityMissing(CapabilityUnavailableException exception) => new(
        ToolCreateStatus.CapabilityUnavailable,
        MissingCapability: exception.Descriptor,
        Error: exception);

    public static ToolCreateResult CreateFailed(Exception error) => new(ToolCreateStatus.CreateFailed, Error: error);
}
