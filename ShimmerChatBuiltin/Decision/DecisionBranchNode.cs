using SharperLLM.Decision;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Decision;

/// <summary>
/// 基于决策模型 choice 的前生成多分支节点。每个分支由「选项 + 可选描述 + 子节点」组成；
/// 决策模型从配置的选项中选出唯一分支，只执行该分支的子节点。没有子节点的分支是显式空操作。
/// </summary>
[NodeInfo("node.decision_branch",
    Icon = "⑂",
    Color = "var(--node-branch)",
    CategoryKeys = ["category.flow", "category.branching"],
    DescriptionKey = "node.decision_branch.desc")]
[NodeEditor(typeof(DecisionBranchNodeEditor))]
public sealed class DecisionBranchNode : DecisionNodeBase, IPreGenerationNode
{
    private const string QuestionName = "branch";

    [NodeProperty("prop.decision_branch.question",
        HintKey = "prop.decision_branch.question.hint",
        MultiLine = true,
        Order = 10)]
    public string Question { get; set; } = "";

    /// <summary>
    /// 选项值、描述、子节点按索引一一对应。不能用嵌套的 Branch 配置对象：
    /// 节点树序列化白名单不接受非节点类型（详见 ConfigNode.ItemsJson 的说明）。
    /// </summary>
    public List<string> BranchOptionValues { get; set; } = new();
    public List<string> BranchOptionDescriptions { get; set; } = new();
    public List<PreGenerationNodeWrapper?> BranchChildren { get; set; } = new();

    public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
    {
        var loc = context.Env.Persistent.LocService;
        var ct = context.CancellationToken;

        if (string.IsNullOrWhiteSpace(Question))
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc["node_err.decision_question_empty"]);
        }

        var values = BranchOptionValues ?? new List<string>();
        var descriptions = BranchOptionDescriptions ?? new List<string>();
        var children = BranchChildren ?? new List<PreGenerationNodeWrapper?>();

        if (values.Count == 0)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc["node_err.decision_branch_no_options"]);
        }

        if (values.Count != descriptions.Count || values.Count != children.Count)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ParameterError,
                loc.Format("node_err.decision_branch_broken_lists",
                    values.Count, descriptions.Count, children.Count));
        }

        var choices = new List<DecisionChoiceOption>(values.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            if (string.IsNullOrWhiteSpace(value))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc.Format("node_err.decision_branch_empty_option", index + 1));
            }

            if (!seen.Add(value))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc.Format("node_err.decision_branch_duplicate_option", value));
            }

            choices.Add(new DecisionChoiceOption(
                value,
                string.IsNullOrWhiteSpace(descriptions[index]) ? null : descriptions[index]));
        }

        var (inputText, inputFailure) = await ResolveInputAsync(context, ct).ConfigureAwait(false);
        if (inputFailure is not null)
            return inputFailure;

        var request = new DecisionRequest(
            inputText!,
            [new ChoiceDecisionQuestion(QuestionName, Question, choices)]);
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

        if (answer is not IChoiceDecisionAnswer choice)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_answer_type_mismatch",
                    QuestionName, "choice", answer.GetType().Name));
        }

        var selectedIndex = values.FindIndex(v => string.Equals(v, choice.Choice, StringComparison.Ordinal));
        if (selectedIndex < 0)
        {
            return NodeResult.Failure(
                NodeErrorCodes.ServiceError,
                loc.Format("node_err.decision_choice_not_configured", choice.Choice));
        }

        var child = children[selectedIndex];
        if (child is null)
            return NodeResult.SuccessResult();

        return await child.ExecuteAsync(context).ConfigureAwait(false);
    }
}
