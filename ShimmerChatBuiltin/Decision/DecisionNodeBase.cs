using Newtonsoft.Json;
using SharperLLM.Decision;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Decision;

/// <summary>
/// 所有决策类前生成节点的公共部分：选择决策模型配置、解析输入来源、调用客户端，
/// 并把失败统一转换为带错误码的 <see cref="NodeResult"/>。
/// </summary>
public abstract class DecisionNodeBase : DecisionInputSource
{
    private static readonly DecisionInputResolver InputResolver = new();

    [NodeProperty("prop.decision.api_config",
        HintKey = "prop.decision.api_config.hint",
        OptionsKey = "decision_apis",
        OptionsSearchable = true,
        ShowOptionDescription = true,
        OptionsDefaultLabelKey = "prop.decision.api_config.default",
        Order = 100)]
    public string DecisionApiConfigId { get; set; } = "";

    /// <summary>测试注入点；正常执行始终从 KVData 的配置构造真实客户端。</summary>
    [JsonIgnore]
    internal IDecisionModelClient? ClientOverride { get; set; }

    protected async Task<(string? Input, NodeResult? Failure)> ResolveInputAsync(
        PreNodeExecutionContext context,
        CancellationToken cancellationToken)
    {
        var resolution = await InputResolver.ResolveAsync(this, context, cancellationToken).ConfigureAwait(false);
        if (resolution.Success)
            return (resolution.Input, null);

        return (null, NodeResult.Failure(
            resolution.Code ?? NodeErrorCodes.ServiceError,
            resolution.Message ?? "Decision input resolution failed.",
            resolution.Details));
    }

    protected async Task<(DecisionResponse? Response, NodeResult? Failure)> DecideAsync(
        PreNodeExecutionContext context,
        DecisionRequest request,
        CancellationToken cancellationToken)
    {
        var client = ClientOverride;
        if (client is null)
        {
            var loc = context.Env.Persistent.LocService;
            var (config, error) = DecisionApiConfigStore.Find(
                context.Env.Persistent.KVData, DecisionApiConfigId);

            if (error is not null)
            {
                context.Env.Persistent.DebugOutput.Write(
                    "DecisionModel", "Config", $"Failed to load decision model configs: {error}");
                return (null, NodeResult.Failure(
                    NodeErrorCodes.ServiceError,
                    loc.Format("node_err.decision_config_load_failed", error),
                    error));
            }

            if (config is null)
            {
                return (null, NodeResult.Failure(
                    NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.decision_config_missing",
                        string.IsNullOrWhiteSpace(DecisionApiConfigId) ? "(none)" : DecisionApiConfigId)));
            }

            try
            {
                client = DecisionApiConfigStore.CreateSetting(config).Client;
            }
            catch (Exception ex)
            {
                return (null, NodeResult.Failure(
                    NodeErrorCodes.ApiUnavailable,
                    loc.Format("node_err.decision_config_invalid", ex.Message),
                    ex.ToString()));
            }
        }

        try
        {
            return (await client.DecideAsync(request, cancellationToken).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DecisionApiException ex)
        {
            var loc = context.Env.Persistent.LocService;
            context.Env.Persistent.DebugOutput.Write(
                "DecisionModel", "Error", $"{ex.Code}: {ex.Message}\n{ex.ResponseBody}");
            return (null, NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_api_failed", ex.Message),
                ex.ToString()));
        }
        catch (ArgumentException ex)
        {
            var loc = context.Env.Persistent.LocService;
            return (null, NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc.Format("node_err.decision_request_invalid", ex.Message),
                ex.ToString()));
        }
        catch (Exception ex)
        {
            var loc = context.Env.Persistent.LocService;
            context.Env.Persistent.DebugOutput.Write(
                "DecisionModel", "Error", $"{ex.GetType().Name}: {ex.Message}");
            return (null, NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_api_failed", ex.Message),
                ex.ToString()));
        }
    }
}
