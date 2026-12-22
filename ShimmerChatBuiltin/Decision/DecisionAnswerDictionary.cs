using SharperLLM.Decision;

namespace ShimmerChatBuiltin.Decision;

/// <summary>
/// 把强类型决策答案转换为 SharedState 可直接存放的普通字典。
/// 结构：每个问题名 → 含 type 及该类型的原始数值字段（不把概率提前阈值化成 bool）。
/// </summary>
public static class DecisionAnswerDictionary
{
    public static Dictionary<string, object> ToDictionary(DecisionResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var answer in response.Answers)
        {
            if (string.IsNullOrWhiteSpace(answer.Name))
                throw new InvalidOperationException("Decision answer has no question name.");
            if (!result.TryAdd(answer.Name, ToValue(answer)))
                throw new InvalidOperationException($"Duplicate decision answer name '{answer.Name}'.");
        }

        return result;
    }

    public static object ToValue(IDecisionAnswer answer) => answer switch
    {
        IBooleanDecisionAnswer boolean => new Dictionary<string, object>
        {
            ["type"] = "boolean",
            ["probability"] = boolean.Probability
        },
        IChoiceDecisionAnswer choice => BuildChoice(choice),
        IScoreDecisionAnswer score => BuildScore(score),
        IRefusalDecisionAnswer => new Dictionary<string, object>
        {
            ["type"] = "refusal"
        },
        _ => throw new InvalidOperationException(
            $"Unsupported decision answer type '{answer.GetType().Name}'.")
    };

    private static Dictionary<string, object> BuildChoice(IChoiceDecisionAnswer answer)
    {
        var value = new Dictionary<string, object>
        {
            ["type"] = "choice",
            ["choice"] = answer.Choice,
            ["probabilities"] = new Dictionary<string, double>(answer.Probabilities)
        };
        if (answer.Confidence is { } confidence)
            value["confidence"] = confidence;
        return value;
    }

    private static Dictionary<string, object> BuildScore(IScoreDecisionAnswer answer)
    {
        var value = new Dictionary<string, object>
        {
            ["type"] = "score",
            ["score"] = answer.Score,
            ["probabilities"] = answer.Probabilities.ToList(),
            ["levels"] = answer.Labels.ToList()
        };
        if (answer.Confidence is { } confidence)
            value["confidence"] = confidence;
        return value;
    }
}
