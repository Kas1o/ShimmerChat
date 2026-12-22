using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using SharperLLM.Decision;

namespace ShimmerChatLib.Tests.Decision;

public class DecisionClientTests
{
    [Fact]
    public async Task OpenAIClient_BuildsRequestAndParsesAllAnswerForms()
    {
        var handler = new RecordingHandler
        {
            ResponseBody = """
            {
              "model": "gpt-6-luna",
              "answers": [
                {"type": "predicate", "name": "damaged", "probability": 0.92},
                {
                  "type": "choice", "name": "team",
                  "choice": "billing", "confidence": 0.6,
                  "probabilities": [
                    {"value": "billing", "probability": 0.8},
                    {"value": "technical", "probability": 0.2}
                  ]
                },
                {
                  "type": "score", "name": "severity",
                  "score": 1.1, "confidence": 0.4,
                  "probabilities": [
                    {"value": 0, "label": "low", "probability": 0.2},
                    {"value": 1, "label": "mid", "probability": 0.5},
                    {"value": 2, "label": "high", "probability": 0.3}
                  ]
                },
                {"type": "refusal", "name": "blocked"}
              ]
            }
            """
        };
        using var http = new HttpClient(handler);
        var client = new OpenAIDecisionsClient(http, "https://example.test/v1/decisions", "test-key", "gpt-6-luna");

        var request = new DecisionRequest(
            "The package arrived damaged.",
            [
                new BooleanDecisionQuestion("damaged", "Is the package damaged?"),
                new ChoiceDecisionQuestion("team", "Which team owns this?",
                    [new DecisionChoiceOption("billing", "Refunds"), new DecisionChoiceOption("technical")]),
                new ScoreDecisionQuestion("severity", "How severe is it?",
                    [new DecisionScoreLevel("low"), new DecisionScoreLevel("mid"), new DecisionScoreLevel("high")]),
                new BooleanDecisionQuestion("blocked", "Should this be blocked?")
            ]);

        var response = await client.DecideAsync(request);

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Uri.Should().Be(new Uri("https://example.test/v1/decisions"));
        handler.Authorization.Should().Be("Bearer test-key");
        handler.ContentType.Should().StartWith("application/json");

        var body = JObject.Parse(handler.RequestBody!);
        body["model"]!.Value<string>().Should().Be("gpt-6-luna");
        body["input"]!.Value<string>().Should().Be("The package arrived damaged.");
        var questions = body["questions"]!.Should().BeOfType<JArray>().Subject;
        questions.Count.Should().Be(4);
        questions[0]!["type"]!.Value<string>().Should().Be("predicate");
        questions[0]!["name"]!.Value<string>().Should().Be("damaged");
        questions[1]!["type"]!.Value<string>().Should().Be("choice");
        questions[1]!["choices"]![0]!["value"]!.Value<string>().Should().Be("billing");
        questions[1]!["choices"]![0]!["description"]!.Value<string>().Should().Be("Refunds");
        questions[2]!["type"]!.Value<string>().Should().Be("score");
        questions[2]!["levels"]![2]!["label"]!.Value<string>().Should().Be("high");

        response.Model.Should().Be("gpt-6-luna");
        response.Answers.Should().HaveCount(4);
        response.Answers[0].Should().BeOfType<BooleanDecisionAnswer>()
            .Which.Probability.Should().BeApproximately(0.92, 1e-9);
        var choice = response.Answers[1].Should().BeOfType<ChoiceDecisionAnswer>().Subject;
        choice.Choice.Should().Be("billing");
        choice.Confidence.Should().Be(0.6);
        choice.Probabilities["billing"].Should().BeApproximately(0.8, 1e-9);
        var score = response.Answers[2].Should().BeOfType<ScoreDecisionAnswer>().Subject;
        score.Score.Should().BeApproximately(1.1, 1e-9);
        score.Labels.Should().Equal("low", "mid", "high");
        score.Probabilities.Should().Equal(0.2, 0.5, 0.3);
        response.Answers[3].Should().BeOfType<RefusalDecisionAnswer>().Which.Name.Should().Be("blocked");
    }

    [Fact]
    public async Task OpenAIClient_InvalidResponse_IsExplicitProtocolFailure()
    {
        var handler = new RecordingHandler
        {
            ResponseBody = """{"model":"gpt-6-luna","answers":[{"type":"predicate","name":"a","probability":0.5}]}"""
        };
        using var http = new HttpClient(handler);
        var client = new OpenAIDecisionsClient(http, "https://example.test/v1/decisions", null, "gpt-6-luna");
        var request = new DecisionRequest("input", [
            new BooleanDecisionQuestion("a", "A?"),
            new BooleanDecisionQuestion("b", "B?")
        ]);

        var act = () => client.DecideAsync(request);

        var error = await act.Should().ThrowAsync<DecisionApiException>();
        error.Which.Code.Should().Be(DecisionErrorCodes.InvalidResponse);
        error.Which.Message.Should().Contain("expected 2 answers");
    }

    [Fact]
    public async Task OpenAIClient_HttpError_KeepsStatusAndBody()
    {
        var handler = new RecordingHandler
        {
            StatusCode = HttpStatusCode.TooManyRequests,
            ResponseBody = """{"error":{"message":"rate limited"}}"""
        };
        using var http = new HttpClient(handler);
        var client = new OpenAIDecisionsClient(http, "https://example.test/v1/decisions", "k", "gpt-6-luna");

        var act = () => client.DecideAsync(new DecisionRequest("input", [
            new BooleanDecisionQuestion("a", "A?")]));

        var error = await act.Should().ThrowAsync<DecisionApiException>();
        error.Which.Code.Should().Be(DecisionErrorCodes.HttpError);
        error.Which.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        error.Which.ResponseBody.Should().Contain("rate limited");
    }

    [Fact]
    public async Task SystemOneClient_BuildsRequestAndParsesAllAnswerForms()
    {
        var handler = new RecordingHandler
        {
            ResponseBody = """
            {
              "model": "jev-1.16.0",
              "answers": {
                "is_billing": {"type": "noul", "noul": 0.98},
                "team": {
                  "type": "choice", "choice": "billing",
                  "confidence": 0.6,
                  "probabilities": {"billing": 0.8, "technical": 0.2}
                },
                "urgency": {
                  "type": "score", "score": 1.7,
                  "confidence": 0.55,
                  "legend": {"0": "Can wait", "1": "Today", "2": "Now"},
                  "probabilities": {"0": 0.1, "1": 0.1, "2": 0.8}
                }
              },
              "usage": {"input_tokens": 120, "output_tokens": 12}
            }
            """
        };
        using var http = new HttpClient(handler);
        var client = new SystemOneDecisionsClient(http, "https://example.test/v1/systemone", "test-key", "jev-1.16.0");

        var response = await client.DecideAsync(new DecisionRequest(
            "I was charged twice.",
            [
                new BooleanDecisionQuestion("is_billing", "Is this about billing?"),
                new ChoiceDecisionQuestion("team", "Which team?",
                    [new DecisionChoiceOption("billing", null), new DecisionChoiceOption("technical", "Software issues")]),
                new ScoreDecisionQuestion("urgency", "How urgent?",
                    [new DecisionScoreLevel("Can wait"), new DecisionScoreLevel("Today"), new DecisionScoreLevel("Now")])
            ]));

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Uri.Should().Be(new Uri("https://example.test/v1/systemone"));
        handler.Authorization.Should().Be("Bearer test-key");
        var body = JObject.Parse(handler.RequestBody!);
        body["model"]!.Value<string>().Should().Be("jev-1.16.0");
        body["state"]!.Value<string>().Should().Be("I was charged twice.");
        var questions = body["questions"]!.Should().BeOfType<JObject>().Subject;
        questions["is_billing"]!["type"]!.Value<string>().Should().Be("noul");
        questions["team"]!["type"]!.Value<string>().Should().Be("choice");
        questions["team"]!["criteria"]!.Should().BeOfType<JObject>()
            .Which["technical"]!.Value<string>().Should().Be("Software issues");
        questions["urgency"]!["type"]!.Value<string>().Should().Be("score");
        questions["urgency"]!["criteria"]!.Should().BeOfType<JArray>()
            .Which[2]!.Value<string>().Should().Be("Now");

        response.Model.Should().Be("jev-1.16.0");
        response.Answers.Should().HaveCount(3);
        response.Answers[0].Should().BeOfType<BooleanDecisionAnswer>()
            .Which.Probability.Should().BeApproximately(0.98, 1e-9);
        var choice = response.Answers[1].Should().BeOfType<ChoiceDecisionAnswer>().Subject;
        choice.Choice.Should().Be("billing");
        choice.Probabilities["technical"].Should().BeApproximately(0.2, 1e-9);
        var score = response.Answers[2].Should().BeOfType<ScoreDecisionAnswer>().Subject;
        score.Score.Should().BeApproximately(1.7, 1e-9);
        score.Probabilities.Should().Equal(0.1, 0.1, 0.8);
        score.Labels.Should().Equal("Can wait", "Today", "Now");
    }

    [Fact]
    public async Task SystemOneClient_MissingAnswerName_IsExplicitProtocolFailure()
    {
        var handler = new RecordingHandler
        {
            ResponseBody = """{"model":"jev","answers":{"other":{"type":"noul","noul":0.5}}}"""
        };
        using var http = new HttpClient(handler);
        var client = new SystemOneDecisionsClient(http, "https://example.test/v1/systemone", null, "jev");

        var act = () => client.DecideAsync(new DecisionRequest("input", [
            new BooleanDecisionQuestion("wanted", "Wanted?")]));

        var error = await act.Should().ThrowAsync<DecisionApiException>();
        error.Which.Code.Should().Be(DecisionErrorCodes.InvalidResponse);
    }

    [Fact]
    public async Task OpenAIClient_ChoiceOptionCountIsValidatedBeforeSending()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = new OpenAIDecisionsClient(http, "https://example.test/v1/decisions", null, "gpt-6-luna");

        var act = () => client.DecideAsync(new DecisionRequest("input", [
            new ChoiceDecisionQuestion("team", "Which team?", [new DecisionChoiceOption("only")])]));

        await act.Should().ThrowAsync<ArgumentException>();
        handler.RequestBody.Should().BeNull();
    }

    [Fact]
    public async Task Client_CallerCancellation_PropagatesOperationCanceledException()
    {
        var handler = new CancellableHandler();
        using var http = new HttpClient(handler);
        var client = new OpenAIDecisionsClient(http, "https://example.test/v1/decisions", null, "gpt-6-luna");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var act = () => client.DecideAsync(
            new DecisionRequest("input", [new BooleanDecisionQuestion("a", "A?")]),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string ResponseBody { get; set; } = """{"model":"m","answers":[]}""";
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public string? ContentType { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            ContentType = request.Content?.Headers.ContentType?.ToString();
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class CancellableHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }
}
