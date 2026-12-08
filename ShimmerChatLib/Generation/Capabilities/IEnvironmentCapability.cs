using System.Reflection;

namespace ShimmerChatLib.Generation;

/// <summary>
/// 环境能力契约的标记接口。能力是「当前执行环境能做什么」的显式声明，
/// 不是宿主服务本身；能力集只保存能力契约类型到实现的映射。
/// </summary>
public interface IEnvironmentCapability
{
}

/// <summary>
/// 能力契约的稳定元数据。Id 用于日志/错误信息，NameKey 用于本地化显示。
/// </summary>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class, Inherited = false)]
public sealed class CapabilityInfoAttribute : Attribute
{
    public CapabilityInfoAttribute(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id;
    }

    /// <summary>稳定标识；发布后不要随类型重命名改变。</summary>
    public string Id { get; }

    /// <summary>可选的本地化 Key；缺省时回退到 <see cref="Id"/>。</summary>
    public string? NameKey { get; init; }
}

/// <summary>能力契约的可读描述，用于错误信息与诊断。</summary>
public sealed record CapabilityDescriptor(string Id, Type ContractType, string? NameKey)
{
    public static CapabilityDescriptor From(Type contractType)
    {
        ArgumentNullException.ThrowIfNull(contractType);
        var info = contractType.GetCustomAttribute<CapabilityInfoAttribute>(inherit: false);
        return new CapabilityDescriptor(
            info?.Id ?? contractType.FullName ?? contractType.Name,
            contractType,
            info?.NameKey);
    }
}

/// <summary>
/// 工具/节点在构造期要求能力，但当前环境没有提供时抛出。
/// 这是「预期内的环境不匹配」，由工具工厂转换为结构化失败，不应被吞掉。
/// </summary>
public sealed class CapabilityUnavailableException : Exception
{
    public CapabilityUnavailableException(Type capabilityType, string? message = null)
        : base(message ?? $"Environment capability '{capabilityType?.FullName ?? "unknown"}' is not available in this environment.")
    {
        ArgumentNullException.ThrowIfNull(capabilityType);
        CapabilityType = capabilityType;
    }

    public Type CapabilityType { get; }

    public CapabilityDescriptor Descriptor => CapabilityDescriptor.From(CapabilityType);
}
