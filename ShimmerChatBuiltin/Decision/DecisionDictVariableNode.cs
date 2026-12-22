using SharperLLM.Decision;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Decision;

/// <summary>
/// 一次向决策模型询问多道有类型的问题，把全部答案按问题名写入 SharedState 的一个 Dict 变量。
/// Dict 结构见 <see cref="DecisionAnswerDictionary"/>：保留类型、概率分布、confidence；refusal 也会保留为显式项。
/// </summary>
[NodeInfo("node.decision_dict_variable",
    Icon = "▦",
    Color = "var(--node-fragment)",
    CategoryKeys = ["category.variable"],
    DescriptionKey = "node.decision_dict_variable.desc")]
[NodeEditor(typeof(DecisionDictVariableNodeEditor))]
public sealed class DecisionDictVariableNode : DecisionNodeBase, IPreGenerationNode
{
    [NodeProperty("prop.decision_dict.variable_name",
        HintKey = "prop.decision_dict.variable_name.hint",
        Order = 10)]
    public string VariableName { get; set; } = "";

    /// <summary>DecisionQuestionDefinition 列表的 JSON。使用字符串以兼容节点序列化白名单。</summary>
    public string QuestionsJson { get; set; } = "[]";

    public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
    {
        var loc = context.Env.Persistent.LocService;
        var ct = context.CancellationToken;

        if (string.IsNullOrWhiteSpace(VariableName))
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc["node_err.decision_variable_empty"]);
        }

        if (!DecisionQuestionSet.TryParse(QuestionsJson, out var definitions, out var parseError))
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParseError,
                loc.Format("node_err.decision_questions_parse_failed", parseError ?? "unknown error"),
                parseError);
        }

        if (definitions.Count == 0)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc["node_err.decision_dict_no_questions"]);
        }

        List<IDecisionQuestion> questions;
        try
        {
            questions = definitions.Select(d => d.ToQuestion()).ToList();
        }
        catch (Exception ex)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc.Format("node_err.decision_questions_invalid", ex.Message),
                ex.ToString());
        }

        var (inputText, inputFailure) = await ResolveInputAsync(context, ct).ConfigureAwait(false);
        if (inputFailure is not null)
            return inputFailure;

        var request = new DecisionRequest(inputText!, questions);
        var (response, failure) = await DecideAsync(context, request, ct).ConfigureAwait(false);
        if (failure is not null)
            return failure;

        Dictionary<string, object> answers;
        try
        {
            answers = DecisionAnswerDictionary.ToDictionary(response!);
        }
        catch (Exception ex)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_answers_invalid", ex.Message),
                ex.ToString());
        }

        context.Env.Transient.SharedState[VariableName] = answers;
        return NodeResult.SuccessResult();
    }
}
