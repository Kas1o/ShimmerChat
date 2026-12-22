using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Decision;

/// <summary>决策模型接口协议：两种内核互不兼容，不能只看 URL 后缀。</summary>
public enum DecisionApiProtocol
{
    /// <summary>OpenAI Decisions：input + questions 数组（predicate / choice / score）。</summary>
    OpenAIDecisions = 0,

    /// <summary>System One：state + questions 映射（noul / choice / score）。</summary>
    SystemOne = 1
}

/// <summary>
/// 决策模型配置。与聊天 API 分开保存：决策模型不是 IChatCompletionClient，
/// 也不能出现在聊天 API 选择器里冒充普通对话模型。
/// </summary>
public sealed class DecisionApiConfig
{
    public const string DefaultOpenAIEndpoint = "https://api.openai.com/v1/decisions";
    public const string DefaultOpenAIModel = "gpt-6-luna";
    public const string DefaultSystemOneEndpoint = "https://api.typesafe.ai/v1/systemone";
    public const string DefaultSystemOneModel = "jev-1.16.0";

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public bool Pinned { get; set; }

    public DecisionApiProtocol Protocol { get; set; } = DecisionApiProtocol.OpenAIDecisions;

    /// <summary>完整接口地址（不是 base URL），例如 https://api.openai.com/v1/decisions。</summary>
    public string Endpoint { get; set; } = DefaultOpenAIEndpoint;

    public string ApiKey { get; set; } = "";

    public string Model { get; set; } = DefaultOpenAIModel;

    public DecisionApiConfig Clone() => new()
    {
        Id = Guid.NewGuid(),
        Name = Name,
        Pinned = Pinned,
        Protocol = Protocol,
        Endpoint = Endpoint,
        ApiKey = ApiKey,
        Model = Model
    };

    public static string DefaultEndpointFor(DecisionApiProtocol protocol) => protocol switch
    {
        DecisionApiProtocol.OpenAIDecisions => DefaultOpenAIEndpoint,
        DecisionApiProtocol.SystemOne => DefaultSystemOneEndpoint,
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unknown decision API protocol.")
    };

    public static string DefaultModelFor(DecisionApiProtocol protocol) => protocol switch
    {
        DecisionApiProtocol.OpenAIDecisions => DefaultOpenAIModel,
        DecisionApiProtocol.SystemOne => DefaultSystemOneModel,
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unknown decision API protocol.")
    };
}
