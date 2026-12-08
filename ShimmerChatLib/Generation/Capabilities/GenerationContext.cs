namespace ShimmerChatLib.Generation;

/// <summary>
/// 本次生成的来源。Kind 是字符串而不是 enum，允许第三方提供器声明自己的来源；
/// 它只用于诊断/默认能力选择，不参与安全判断。
/// </summary>
public readonly record struct GenerationOrigin(string Kind)
{
    public static GenerationOrigin User { get; } = new("user");
    public static GenerationOrigin Provider { get; } = new("provider");
    public static GenerationOrigin SubAgent { get; } = new("subagent");
    public static GenerationOrigin PostSubAgent { get; } = new("post_subagent");
    public static GenerationOrigin Test { get; } = new("test");

    public override string ToString() => Kind;
}

/// <summary>环境描述符。用于错误信息、调试与能力派生。</summary>
public sealed record GenerationEnvironmentDescriptor(
    GenerationOrigin Origin,
    Guid ChatGuid,
    Guid AgentGuid,
    string? SourceId = null,
    string? DisplayName = null)
{
    public static GenerationEnvironmentDescriptor Unknown { get; } =
        new(GenerationOrigin.Test, Guid.Empty, Guid.Empty, DisplayName: "unknown");

    public string Display => string.IsNullOrWhiteSpace(DisplayName)
        ? $"{Origin.Kind}:{ChatGuid:N}"
        : $"{Origin.Kind}: {DisplayName}";
}

/// <summary>
/// 生成级上下文：能力集、描述符、资源袋的唯一所有者。
/// <para>
/// 它按「一次生成」构造一次，跨轮次复用；<see cref="PersistentEnv"/> 只是兼容视图，
/// 不拥有能力集/资源。这样 host service、generation、round 三种生命周期不会被混在一起。
/// </para>
/// </summary>
public sealed class GenerationContext
{
    public required GenerationEnvironmentDescriptor Descriptor { get; init; }

    public required EnvironmentCapabilities Capabilities { get; init; }

    /// <summary>与 Context 同生命周期：一次生成。由宿主在生成结束时释放。</summary>
    public GenerationResourceBag Resources { get; } = new();

    public static GenerationContext CreateEmpty() => new()
    {
        Descriptor = GenerationEnvironmentDescriptor.Unknown,
        Capabilities = EnvironmentCapabilities.Empty
    };
}

/// <summary>
/// 一次生成的调用参数。宿主在开始生成时构造，跨轮次复用。
/// </summary>
public sealed class GenerationInvocation
{
    public required GenerationEnvironmentDescriptor Descriptor { get; init; }

    /// <summary>可选的能力提供器（生成提供器插件实现）；在默认能力之后追加。</summary>
    public IEnvironmentCapabilityContributor? Contributor { get; init; }

    /// <summary>
    /// 已构造好的上下文；为 null 时由宿主按 Descriptor + Contributor 构造默认能力集。
    /// 同一个 Invocation 的多次 BuildEnvironment 必须复用同一个 Context。
    /// </summary>
    public GenerationContext? Context { get; init; }

    public static GenerationInvocation ForUser(Chat chat, Agent agent) => new()
    {
        Descriptor = new GenerationEnvironmentDescriptor(
            GenerationOrigin.User, chat.Guid, agent.Guid, DisplayName: chat.Name)
    };

    public static GenerationInvocation ForProvider(
        Chat chat, Agent agent, string sourceId, string? displayName,
        IEnvironmentCapabilityContributor? contributor = null) => new()
    {
        Descriptor = new GenerationEnvironmentDescriptor(
            GenerationOrigin.Provider, chat.Guid, agent.Guid, sourceId, displayName),
        Contributor = contributor
    };
}

/// <summary>
/// 可选的能力提供器。生成提供器实现它即可向当前生成注入自定义能力；
/// 不实现则使用宿主默认能力集。
/// </summary>
public interface IEnvironmentCapabilityContributor
{
    void Contribute(EnvironmentCapabilityBuilder builder, GenerationEnvironmentDescriptor descriptor);
}

/// <summary>
/// 环境上下文的构造与子代理派生。所有能力集都从这里产生，避免各处手工拼装。
/// </summary>
public static class GenerationContextFactory
{
    /// <summary>按 Invocation 构造上下文；已有 Context 时直接复用。</summary>
    public static GenerationContext Create(
        GenerationInvocation invocation,
        Action<EnvironmentCapabilityBuilder>? addDefaults = null)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        if (invocation.Context != null)
            return invocation.Context;

        var builder = new EnvironmentCapabilityBuilder();
        addDefaults?.Invoke(builder);
        invocation.Contributor?.Contribute(builder, invocation.Descriptor);

        return new GenerationContext
        {
            Descriptor = invocation.Descriptor,
            Capabilities = builder.Build()
        };
    }

    /// <summary>
    /// 宿主默认上下文：用户来源注入 UI 交互能力；Provider 来源默认没有交互能力，
    /// 由 <see cref="GenerationInvocation.Contributor"/> 自行追加。
    /// </summary>
    public static GenerationContext CreateForHost(
        GenerationInvocation invocation,
        ShimmerChatLib.Interface.IToolInteractionService? interactions)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        return Create(invocation, builder =>
        {
            if (invocation.Descriptor.Origin == GenerationOrigin.User && interactions != null)
            {
                builder.Add<IUserInteractionCapability>(
                    new HostUiInteractionCapability(interactions, invocation.Descriptor.ChatGuid));
            }
        });
    }

    /// <summary>
    /// 子代理上下文派生。None 不添加能力；Passthrough 包装父级能力；
    /// Consume 添加 SuspendingInteractionCapability，由父 Agent 在收到 waiting_for_input 后恢复。
    /// </summary>
    public static GenerationContext DeriveForSubAgent(
        GenerationContext parent,
        GenerationEnvironmentDescriptor descriptor,
        CapabilityPolicy policy,
        string sourceLabel)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(descriptor);

        var effectiveSourceLabel = string.IsNullOrWhiteSpace(sourceLabel)
            ? descriptor.DisplayName ?? "subagent"
            : sourceLabel.Trim();

        var builder = new EnvironmentCapabilityBuilder();

        switch (policy)
        {
            case CapabilityPolicy.None:
                break;

            case CapabilityPolicy.Consume:
                builder.Add<IUserInteractionCapability>(new SuspendingInteractionCapability());
                break;

            case CapabilityPolicy.Passthrough:
                if (!parent.Capabilities.TryGet<IUserInteractionCapability>(out var parentUi))
                    throw new CapabilityUnavailableException(
                        typeof(IUserInteractionCapability),
                        $"InteractionPolicy=Passthrough but parent environment '{parent.Descriptor.Display}' " +
                        "has no user interaction capability.");

                builder.Add<IUserInteractionCapability>(
                    new ForwardingInteractionCapability(parentUi, effectiveSourceLabel));
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, "Unknown capability policy.");
        }

        return new GenerationContext
        {
            Descriptor = descriptor,
            Capabilities = builder.Build()
        };
    }
}
