using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SharperLLM.Decision;

namespace ShimmerChatBuiltin.Decision;

[JsonConverter(typeof(StringEnumConverter))]
public enum DecisionQuestionForm
{
    Boolean = 0,
    Choice = 1,
    Score = 2
}

public sealed class DecisionOptionDefinition
{
    public string Value { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class DecisionLevelDefinition
{
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>Dict 变量节点里一道问题的可编辑配置。</summary>
public sealed class DecisionQuestionDefinition
{
    public string Name { get; set; } = "";
    public DecisionQuestionForm Form { get; set; } = DecisionQuestionForm.Boolean;
    public string Instructions { get; set; } = "";
    public List<DecisionOptionDefinition> Options { get; set; } = new();
    public List<DecisionLevelDefinition> Levels { get; set; } = new();

    public IDecisionQuestion ToQuestion() => Form switch
    {
        DecisionQuestionForm.Boolean => new BooleanDecisionQuestion(Name, Instructions),
        DecisionQuestionForm.Choice => new ChoiceDecisionQuestion(
            Name,
            Instructions,
            Options.Select(o => new DecisionChoiceOption(
                o.Value,
                string.IsNullOrWhiteSpace(o.Description) ? null : o.Description)).ToList()),
        DecisionQuestionForm.Score => new ScoreDecisionQuestion(
            Name,
            Instructions,
            Levels.Select(l => new DecisionScoreLevel(
                l.Label,
                string.IsNullOrWhiteSpace(l.Description) ? null : l.Description)).ToList()),
        _ => throw new InvalidOperationException($"Unknown decision question form '{Form}'.")
    };
}

/// <summary>
/// 节点里的 questions 以 JSON 字符串保存（与 ConfigNode.ItemsJson 同理）：
/// TypeNameHandling.Objects 会给嵌套配置对象写入 $type，而节点树白名单只认识节点类型。
/// </summary>
public static class DecisionQuestionSet
{
    public static bool TryParse(
        string? json,
        out List<DecisionQuestionDefinition> questions,
        out string? error)
    {
        questions = [];
        error = null;

        if (string.IsNullOrWhiteSpace(json))
            return true;

        try
        {
            var parsed = JsonConvert.DeserializeObject<List<DecisionQuestionDefinition>>(json);
            if (parsed is null)
            {
                error = "Questions JSON could not be parsed as a list.";
                return false;
            }

            if (parsed.Any(q => q is null || q.Options is null || q.Levels is null))
            {
                error = "Questions JSON contains a null question or a null options/levels list.";
                return false;
            }

            questions = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string Serialize(IReadOnlyList<DecisionQuestionDefinition> questions)
        => JsonConvert.SerializeObject(questions, Formatting.None);
}
