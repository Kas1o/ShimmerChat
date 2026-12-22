using Newtonsoft.Json;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Decision;

/// <summary>决策模型配置的唯一持久化入口。</summary>
public static class DecisionApiConfigStore
{
    internal const string StoreSpace = "DecisionApiSettings";
    internal const string StoreKey = "configs";

    /// <summary>
    /// 读取配置列表。空存储是合法的空列表；损坏的 JSON 必须作为错误返回，
    /// 不能把损坏数据当成“没有配置”覆盖掉。
    /// </summary>
    public static (List<DecisionApiConfig> Configs, string? Error) Load(IKVDataService kv)
    {
        ArgumentNullException.ThrowIfNull(kv);

        var json = kv.Read(StoreSpace, StoreKey);
        if (string.IsNullOrWhiteSpace(json))
            return ([], null);

        try
        {
            var configs = JsonConvert.DeserializeObject<List<DecisionApiConfig>>(json);
            if (configs is null)
                return ([], "Decision API config data could not be parsed as a list.");
            if (configs.Any(c => c is null))
                return ([], "Decision API config list contains a null entry.");
            return (configs, null);
        }
        catch (Exception ex)
        {
            return ([], ex.Message);
        }
    }

    public static void Save(IKVDataService kv, IReadOnlyList<DecisionApiConfig> configs)
    {
        ArgumentNullException.ThrowIfNull(kv);
        ArgumentNullException.ThrowIfNull(configs);
        kv.Write(StoreSpace, StoreKey, JsonConvert.SerializeObject(configs));
    }

    public static (DecisionApiConfig? Config, string? Error) Find(IKVDataService kv, string? id)
    {
        var (configs, error) = Load(kv);
        if (error is not null)
            return (null, error);

        if (string.IsNullOrWhiteSpace(id))
            return (null, null);

        return (configs.FirstOrDefault(c => string.Equals(c.Id.ToString(), id, StringComparison.OrdinalIgnoreCase)), null);
    }

    public static DecisionAPISetting CreateSetting(
        DecisionApiConfig config,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var validation = Validate(config);
        if (validation is not null)
            throw new ArgumentException(validation, nameof(config));

        SharperLLM.Decision.IDecisionModelClient client = config.Protocol switch
        {
            DecisionApiProtocol.OpenAIDecisions => httpClient is null
                ? new SharperLLM.Decision.OpenAIDecisionsClient(config.Endpoint, config.ApiKey, config.Model)
                : new SharperLLM.Decision.OpenAIDecisionsClient(httpClient, config.Endpoint, config.ApiKey, config.Model),
            DecisionApiProtocol.SystemOne => httpClient is null
                ? new SharperLLM.Decision.SystemOneDecisionsClient(config.Endpoint, config.ApiKey, config.Model)
                : new SharperLLM.Decision.SystemOneDecisionsClient(httpClient, config.Endpoint, config.ApiKey, config.Model),
            _ => throw new ArgumentOutOfRangeException(nameof(config), config.Protocol, "Unknown decision API protocol.")
        };

        return new DecisionAPISetting
        {
            ConfigId = config.Id.ToString(),
            DisplayName = config.Name,
            Model = config.Model,
            Client = client
        };
    }

    /// <summary>校验配置字段；返回 null 表示可构造客户端，否则返回可读原因。</summary>
    public static string? Validate(DecisionApiConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!Enum.IsDefined(config.Protocol))
            return $"Unknown decision API protocol '{config.Protocol}'.";

        if (string.IsNullOrWhiteSpace(config.Endpoint)
            || !Uri.TryCreate(config.Endpoint.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "Endpoint must be an absolute http/https URL.";
        }

        if (string.IsNullOrWhiteSpace(config.Model))
            return "Model is required.";

        return null;
    }
}
