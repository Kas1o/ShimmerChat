using System.Diagnostics.CodeAnalysis;

namespace ShimmerChatLib.Generation;

/// <summary>
/// 一次生成环境的能力集。构造后不可变：同一次生成内的多个轮次/工具看到同一份能力。
/// 能力按「契约类型」为 Key，例如 <c>Add&lt;IUserInteractionCapability&gt;(impl)</c>；
/// 不要用实现类作为 Key，否则 <c>Require&lt;IUserInteractionCapability&gt;()</c> 找不到。
/// </summary>
public sealed class EnvironmentCapabilities
{
    public static EnvironmentCapabilities Empty { get; } = new(new Dictionary<Type, object>());

    private readonly IReadOnlyDictionary<Type, object> _values;

    internal EnvironmentCapabilities(IReadOnlyDictionary<Type, object> values)
        => _values = values;

    public bool Has<T>() where T : class, IEnvironmentCapability
        => _values.ContainsKey(typeof(T));

    public bool Has(Type contractType)
    {
        ArgumentNullException.ThrowIfNull(contractType);
        return _values.ContainsKey(contractType);
    }

    public bool TryGet<T>([NotNullWhen(true)] out T? value)
        where T : class, IEnvironmentCapability
    {
        if (_values.TryGetValue(typeof(T), out var raw))
        {
            value = (T)raw;
            return true;
        }

        value = null;
        return false;
    }

    public T Require<T>() where T : class, IEnvironmentCapability
        => TryGet<T>(out var value)
            ? value
            : throw new CapabilityUnavailableException(typeof(T));

    /// <summary>当前环境提供的能力契约类型（只读快照）。</summary>
    public IReadOnlyCollection<Type> AvailableTypes => _values.Keys.ToArray();
}

/// <summary>
/// 能力集的构造器。只在环境构造期使用；<see cref="Build"/> 之后不可再修改。
/// </summary>
public sealed class EnvironmentCapabilityBuilder
{
    private readonly Dictionary<Type, object> _values = new();

    /// <summary>显式指定契约类型；不要把实现类当作 Key。</summary>
    public EnvironmentCapabilityBuilder Add<TContract>(TContract implementation)
        where TContract : class, IEnvironmentCapability
    {
        ArgumentNullException.ThrowIfNull(implementation);

        if (!_values.TryAdd(typeof(TContract), implementation))
            throw new InvalidOperationException(
                $"Capability '{typeof(TContract).FullName}' is already registered in this environment.");

        return this;
    }

    public bool Contains<T>() where T : class, IEnvironmentCapability
        => _values.ContainsKey(typeof(T));

    public EnvironmentCapabilities Build()
        => new(new Dictionary<Type, object>(_values));
}
