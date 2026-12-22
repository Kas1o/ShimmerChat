using SharperLLM.Decision;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Decision;

/// <summary>
/// 用决策模型的 yes/no 概率生成一个 Bool 变量写入 SharedState：
/// Value = Probability &gt;= Threshold。概率本身不会被向下取整或隐式阈值化。
/// </summary>
[NodeInfo("node.decision_bool_variable",
    Icon = "✓",
    Color = "var(--node-fragment)",
    CategoryKeys = ["category.variable"],
    DescriptionKey = "node.decision_bool_variable.desc")]
[NodeEditor(typeof(DecisionBoolVariableNodeEditor))]
public sealed class DecisionBoolVariableNode : DecisionNodeBase, IPreGenerationNode
{
    private const string QuestionName = "value";

    [NodeProperty("prop.decision_bool.question",
        HintKey = "prop.decision_bool.question.hint",
        MultiLine = true,
        Order = 10)]
    public string Question { get; set; } = "";

    [NodeProperty("prop.decision_bool.threshold",
        HintKey = "prop.decision_bool.threshold.hint",
        Order = 11)]
    public double Threshold { get; set; } = 0.5;

    [NodeProperty("prop.decision_bool.variable_name",
        HintKey = "prop.decision_bool.variable_name.hint",
        Order = 12)]
    public string VariableName { get; set; } = "";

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

        if (string.IsNullOrWhiteSpace(Question))
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc["node_err.decision_question_empty"]);
        }

        if (!double.IsFinite(Threshold) || Threshold < 0 || Threshold > 1)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc["node_err.decision_threshold_out_of_range"]);
        }

        var (inputText, inputFailure) = await ResolveInputAsync(context, ct).ConfigureAwait(false);
        if (inputFailure is not null)
            return inputFailure;

        var request = new DecisionRequest(
            inputText!,
            [new BooleanDecisionQuestion(QuestionName, Question)]);
        var (response, failure) = await DecideAsync(context, request, ct).ConfigureAwait(false);
        if (failure is not null)
            return failure;

        var answer = response!.Answers.FirstOrDefault(a => string.Equals(a.Name, QuestionName, StringComparison.Ordinal));
        if (answer is null)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_answer_missing", QuestionName));
        }

        if (answer is IRefusalDecisionAnswer)
        {
            return NodeResult.Failure(
                NodeErrorCodes.DecisionRefused,
                loc.Format("node_err.decision_refused", QuestionName));
        }

        if (answer is not IBooleanDecisionAnswer boolean)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_answer_type_mismatch",
                    QuestionName, "boolean", answer.GetType().Name));
        }

        context.Env.Transient.SharedState[VariableName] = boolean.Probability >= Threshold;
        return NodeResult.SuccessResult();
    }
}
