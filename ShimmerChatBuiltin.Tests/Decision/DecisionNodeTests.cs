using SharperLLM.Decision;
using SharperLLM.Util;
using ShimmerChatBuiltin.Decision;

namespace ShimmerChatBuiltin.Tests.Decision;

public class DecisionNodeTests
{
    [Fact]
    public async Task BranchNode_SelectsAndRunsOnlyTheChosenChild()
    {
        var childA = new RecordingPreNode();
        var childB = new RecordingPreNode();
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new ChoiceDecisionAnswer("branch", "b", 0.8,
                new Dictionary<string, double> { ["a"] = 0.2, ["b"] = 0.8 })));
        var node = new DecisionBranchNode
        {
            Question = "Which branch should handle this?",
            BranchOptionValues = ["a", "b"],
            BranchOptionDescriptions = ["Branch A", "Branch B"],
            BranchChildren = [new PreGenerationNodeWrapper(childA), new PreGenerationNodeWrapper(childB)],
            Mode = DecisionInputSourceMode.FullConversation,
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "route me"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        childA.Calls.Should().Be(0);
        childB.Calls.Should().Be(1);
        client.Calls.Should().Be(1);
        client.LastRequest!.Input.Should().Be("[user]\nroute me");
        var question = client.LastRequest.Questions.Should().ContainSingle()
            .Which.Should().BeOfType<ChoiceDecisionQuestion>().Subject;
        question.Choices.Select(o => o.Value).Should().Equal("a", "b");
        question.Choices.Select(o => o.Description).Should().Equal("Branch A", "Branch B");
    }

    [Fact]
    public async Task BranchNode_PropagatesChosenChildFailure()
    {
        var childA = new RecordingPreNode();
        var childB = new RecordingPreNode
        {
            Result = NodeResult.Failure("CHILD_FAILED", "child failed")
        };
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new ChoiceDecisionAnswer("branch", "b", null,
                new Dictionary<string, double> { ["a"] = 0.1, ["b"] = 0.9 })));
        var node = new DecisionBranchNode
        {
            Question = "Which branch?",
            BranchOptionValues = ["a", "b"],
            BranchOptionDescriptions = ["", ""],
            BranchChildren = [new PreGenerationNodeWrapper(childA), new PreGenerationNodeWrapper(childB)],
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "input"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be("CHILD_FAILED");
        childB.Calls.Should().Be(1);
        childA.Calls.Should().Be(0);
    }

    [Fact]
    public async Task BranchNode_RefusalFailsWithoutRunningAnyChild()
    {
        var childA = new RecordingPreNode();
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new RefusalDecisionAnswer("branch")));
        var node = new DecisionBranchNode
        {
            Question = "Which branch?",
            BranchOptionValues = ["a"],
            BranchOptionDescriptions = [""],
            BranchChildren = [new PreGenerationNodeWrapper(childA)],
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "input"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DecisionRefused);
        childA.Calls.Should().Be(0);
    }

    [Fact]
    public async Task BranchNode_MismatchedListsFailBeforeCallingModel()
    {
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new ChoiceDecisionAnswer("branch", "a", null, new Dictionary<string, double> { ["a"] = 1 })));
        var node = new DecisionBranchNode
        {
            Question = "Which branch?",
            BranchOptionValues = ["a"],
            BranchOptionDescriptions = [],
            BranchChildren = [null],
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "input"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
        client.Calls.Should().Be(0);
    }

    [Fact]
    public async Task BoolNode_UsesProbabilityAndThreshold()
    {
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new BooleanDecisionAnswer("value", 0.7)));
        var node = new DecisionBoolVariableNode
        {
            Question = "Is this a refund request?",
            Threshold = 0.7,
            VariableName = "wants_refund",
            Mode = DecisionInputSourceMode.UserInput,
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext(out var env, (PromptBuilder.From.user, "refund please"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        env.Transient.SharedState["wants_refund"].Should().Be(true);
        client.LastRequest!.Input.Should().Be("refund please");
        client.LastRequest.Questions.Should().ContainSingle()
            .Which.Should().BeOfType<BooleanDecisionQuestion>()
            .Which.Instructions.Should().Be("Is this a refund request?");
    }

    [Fact]
    public async Task BoolNode_ProbabilityBelowThresholdWritesFalse()
    {
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new BooleanDecisionAnswer("value", 0.4)));
        var node = new DecisionBoolVariableNode
        {
            Question = "Is this a refund request?",
            Threshold = 0.5,
            VariableName = "wants_refund",
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext(out var env, (PromptBuilder.From.user, "hello"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        env.Transient.SharedState["wants_refund"].Should().Be(false);
    }

    [Fact]
    public async Task BoolNode_RefusalFailsAndDoesNotWriteVariable()
    {
        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new RefusalDecisionAnswer("value")));
        var node = new DecisionBoolVariableNode
        {
            Question = "Is this allowed?",
            VariableName = "allowed",
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext(out var env, (PromptBuilder.From.user, "input"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DecisionRefused);
        env.Transient.SharedState.Should().NotContainKey("allowed");
    }

    [Fact]
    public async Task DictNode_AsksMixedQuestionsAndWritesTypedDictionaryVariable()
    {
        var questionsJson = DecisionQuestionSet.Serialize(
        [
            new DecisionQuestionDefinition
            {
                Name = "is_refund",
                Form = DecisionQuestionForm.Boolean,
                Instructions = "Does the user ask for a refund?"
            },
            new DecisionQuestionDefinition
            {
                Name = "team",
                Form = DecisionQuestionForm.Choice,
                Instructions = "Which team should handle this?",
                Options =
                [
                    new DecisionOptionDefinition { Value = "billing", Description = "Money" },
                    new DecisionOptionDefinition { Value = "technical" }
                ]
            },
            new DecisionQuestionDefinition
            {
                Name = "severity",
                Form = DecisionQuestionForm.Score,
                Instructions = "How severe is this?",
                Levels =
                [
                    new DecisionLevelDefinition { Label = "low" },
                    new DecisionLevelDefinition { Label = "high", Description = "Urgent" }
                ]
            },
            new DecisionQuestionDefinition
            {
                Name = "blocked",
                Form = DecisionQuestionForm.Boolean,
                Instructions = "Should this be blocked?"
            }
        ]);

        var client = new FakeDecisionClient(_ => DecisionTestHarness.Response(
            new BooleanDecisionAnswer("is_refund", 0.92),
            new ChoiceDecisionAnswer("team", "billing", 0.7,
                new Dictionary<string, double> { ["billing"] = 0.7, ["technical"] = 0.3 }),
            new ScoreDecisionAnswer("severity", 1.5, 0.6, [0.2, 0.8], ["low", "high"]),
            new RefusalDecisionAnswer("blocked")));
        var node = new DecisionDictVariableNode
        {
            VariableName = "decision",
            QuestionsJson = questionsJson,
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext(out var env, (PromptBuilder.From.user, "refund me"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeTrue();
        client.LastRequest!.Questions.Should().HaveCount(4);
        var choiceQuestion = client.LastRequest.Questions[1].Should().BeOfType<ChoiceDecisionQuestion>().Subject;
        choiceQuestion.Choices.Should().Equal(
            new DecisionChoiceOption("billing", "Money"),
            new DecisionChoiceOption("technical"));
        var scoreQuestion = client.LastRequest.Questions[2].Should().BeOfType<ScoreDecisionQuestion>().Subject;
        scoreQuestion.Levels.Should().Equal(
            new DecisionScoreLevel("low"),
            new DecisionScoreLevel("high", "Urgent"));

        var dict = env.Transient.SharedState["decision"].Should().BeOfType<Dictionary<string, object>>().Subject;
        dict.Keys.Should().Equal("is_refund", "team", "severity", "blocked");
        var refund = dict["is_refund"].Should().BeOfType<Dictionary<string, object>>().Subject;
        refund["type"].Should().Be("boolean");
        refund["probability"].Should().Be(0.92);
        var team = dict["team"].Should().BeOfType<Dictionary<string, object>>().Subject;
        team["type"].Should().Be("choice");
        team["choice"].Should().Be("billing");
        team["confidence"].Should().Be(0.7);
        team["probabilities"].Should().BeOfType<Dictionary<string, double>>()
            .Which["billing"].Should().Be(0.7);
        var severity = dict["severity"].Should().BeOfType<Dictionary<string, object>>().Subject;
        severity["type"].Should().Be("score");
        severity["score"].Should().Be(1.5);
        severity["probabilities"].Should().BeOfType<List<double>>().Which.Should().Equal(0.2, 0.8);
        severity["levels"].Should().BeOfType<List<string>>().Which.Should().Equal("low", "high");
        dict["blocked"].Should().BeOfType<Dictionary<string, object>>()
            .Which["type"].Should().Be("refusal");
    }

    [Fact]
    public async Task DictNode_EmptyQuestionsFailsExplicitly()
    {
        var client = new FakeDecisionClient(_ => throw new InvalidOperationException("client must not be called"));
        var node = new DecisionDictVariableNode
        {
            VariableName = "decision",
            QuestionsJson = "[]",
            ClientOverride = client
        };
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "input"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
        client.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Node_MissingModelConfiguration_IsExplicitFailure()
    {
        var node = new DecisionBoolVariableNode
        {
            Question = "Is this allowed?",
            VariableName = "allowed",
            DecisionApiConfigId = "missing"
        };
        var context = DecisionTestHarness.CreateContext((PromptBuilder.From.user, "input"));

        var result = await node.ExecuteAsync(context);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        context.Env.Transient.SharedState.Should().NotContainKey("allowed");
    }
}
