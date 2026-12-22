using SharperLLM.Decision;

namespace ShimmerChatLib.Generation;

/// <summary>
/// 管线运行时使用的决策模型配置视图：只暴露客户端和用于诊断的配置元数据。
/// 具体协议（OpenAI Decisions / System One）、密钥与端点由实现侧配置保存和构造客户端。
/// </summary>
public sealed class DecisionAPISetting
{
    public required string ConfigId { get; init; }
    public required string DisplayName { get; init; }
    public required string Model { get; init; }
    public required IDecisionModelClient Client { get; init; }
}
