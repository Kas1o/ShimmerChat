using System.Globalization;
using SharperLLM.Decision;
using SharperLLM.Util;
using ShimmerChatBuiltin.Decision;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Decision;

internal static class DecisionTestHarness
{
    public static PreNodeExecutionContext CreateContext(
        out PreGenerationEnv env,
        params (PromptBuilder.From from, string content)[] fragments)
    {
        var persistent = new PersistentEnv
        {
            KVData = new InMemoryKvData(),
            ToolRegistry = Mock.Of<IToolRegistry>(),
            Serializer = Mock.Of<IPreGenerationNodeSerializer>(),
            LocService = new PassthroughLoc(),
            DebugOutput = Mock.Of<IDebugOutputService>(),
            Chat = new Chat { Name = "DecisionTestChat" },
            Agent = Agent.Create("DecisionTestAgent", "")
        };
        env = new PreGenerationEnv(persistent);
        foreach (var (from, content) in fragments)
        {
            env.Transient.Fragments.Add(new ContextSegment
            {
                Message = new ChatMessage { Content = content },
                From = from
            });
        }

        return new PreNodeExecutionContext(env);
    }

    public static PreNodeExecutionContext CreateContext(
        params (PromptBuilder.From from, string content)[] fragments)
        => CreateContext(out _, fragments);

    public static DecisionResponse Response(params IDecisionAnswer[] answers)
        => new("test-model", answers);
}

internal sealed class InMemoryKvData : IKVDataService
{
    private readonly Dictionary<(string Space, string Key), string> _values = new();

    public string? Read(string spaceId, string key)
        => _values.TryGetValue((spaceId, key), out var value) ? value : null;

    public void Write(string spaceId, string key, string value)
        => _values[(spaceId, key)] = value;
}

internal sealed class PassthroughLoc : ILocService
{
    public string CurrentCulture => "en-US";
    public IReadOnlyList<string> SupportedCultures => ["en-US"];
    public string this[string key] => key;
    public string Format(string key, params object[] args)
        => string.Format(CultureInfo.InvariantCulture, key, args);
    public string Format(string key, params (string name, object value)[] args) => key;
    public void SetCulture(string culture) { }
}

internal sealed class FakeDecisionClient : IDecisionModelClient
{
    private readonly Func<DecisionRequest, DecisionResponse> _respond;

    public FakeDecisionClient(Func<DecisionRequest, DecisionResponse> respond)
        => _respond = respond;

    public int Calls { get; private set; }
    public DecisionRequest? LastRequest { get; private set; }
    public CancellationToken LastCancellationToken { get; private set; }

    public Task<DecisionResponse> DecideAsync(
        DecisionRequest request,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        LastRequest = request;
        LastCancellationToken = cancellationToken;
        return Task.FromResult(_respond(request));
    }
}

internal sealed class RecordingPreNode : IPreGenerationNode
{
    public NodeResult Result { get; set; } = NodeResult.SuccessResult();
    public int Calls { get; private set; }

    public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
    {
        Calls++;
        return Task.FromResult(Result);
    }
}
