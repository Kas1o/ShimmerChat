using ShimmerChatBuiltin.Options;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Decision;

/// <summary>节点下拉：选择一条决策模型配置（与聊天 API 配置完全分开）。</summary>
public sealed class DecisionApiOptionsProvider : KVListOptionsProvider<DecisionApiConfig>
{
    public override string Key => "decision_apis";

    protected override string SpaceId => DecisionApiConfigStore.StoreSpace;

    protected override string StoreKey => DecisionApiConfigStore.StoreKey;

    protected override string GetId(DecisionApiConfig item, IServiceProvider services) => item.Id.ToString();

    protected override string GetLabel(DecisionApiConfig item, IServiceProvider services)
    {
        if (!string.IsNullOrWhiteSpace(item.Name))
            return item.Name;
        return OptionsProviderLoc.Get(services, "config_ui.untitled", "Untitled");
    }

    protected override string? GetGroup(DecisionApiConfig item, IServiceProvider services)
        => item.Protocol.ToString();

    protected override string? GetDescription(DecisionApiConfig item, IServiceProvider services)
        => string.IsNullOrWhiteSpace(item.Model) ? item.Endpoint : $"{item.Model} · {item.Endpoint}";

    protected override IReadOnlyList<string>? GetSearchTerms(DecisionApiConfig item, IServiceProvider services) =>
        [item.Protocol.ToString(), item.Id.ToString(), item.Endpoint, item.Model];
}
