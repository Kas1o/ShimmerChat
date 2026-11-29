using ShimmerChatBuiltin.Tests.SubAgent;
using ShimmerChatBuiltin.WebSearch;

namespace ShimmerChatBuiltin.Tests.WebSearch;

/// <summary>
/// web_search / web_fetch 迁移到 IToolV3 后的契约：结构化失败、错误详情透传，
/// 以及取消令牌真正抵达提供方的 HTTP 调用（用户停止时请求会被取消，而不是等超时）。
/// </summary>
public class WebSearchToolTests
{
    private readonly FakeKVDataService _kv = new();

    private const string TavilyConfig =
        """{"ActiveProvider":2,"Providers":{"2":{"ApiKey":"tvly-key"}},"MaxResults":5,"TimeoutSeconds":30}""";

    private WebSearchToolV2 SearchTool(IWebSearchProvider provider, WebSearchProviderKind kind = WebSearchProviderKind.FromSettings) =>
        new(_kv, kind, (_, _) => new WebSearchProviderResolution
        {
            Provider = provider,
            ResolvedKind = WebSearchProviderKind.Tavily
        });

    private WebFetchToolV2 FetchTool(IWebSearchProvider provider) =>
        new(_kv, WebSearchProviderKind.FromSettings, (_, _) => new WebSearchProviderResolution
        {
            Provider = provider,
            ResolvedKind = WebSearchProviderKind.Tavily
        });

    private void SaveConfig(string json = TavilyConfig) => _kv.Write("WebSearch", "Config", json);

    private static ToolInvocationContext Context(object args) => new()
    {
        ToolCallId = "call-1",
        ToolName = "web_search",
        ArgumentsJson = Newtonsoft.Json.JsonConvert.SerializeObject(args),
        RoundIndex = 0
    };

    [Fact]
    public async Task Search_ReturnsFormattedResultsAndPassesToken()
    {
        SaveConfig();
        var provider = new FakeWebSearchProvider();

        using var cts = new CancellationTokenSource();
        var result = await SearchTool(provider).ExecuteAsync(Context(new { query = "shimmer" }), cts.Token);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("https://example.com/1");
        provider.Requests.Should().ContainSingle();
        provider.Requests[0].Query.Should().Be("shimmer");

        // 关键：工具不再写死 CancellationToken.None
        provider.LastSearchToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task Search_MissingQuery_ReturnsInvalidArguments()
    {
        SaveConfig();

        var result = await SearchTool(new FakeWebSearchProvider())
            .ExecuteAsync(Context(new { }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Search_InvalidConfig_ReturnsConfigInvalidWithDetails()
    {
        SaveConfig("{ broken");
        var provider = new FakeWebSearchProvider();

        var result = await SearchTool(provider).ExecuteAsync(
            Context(new { query = "x" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.ConfigInvalid);
        result.Details.Should().Contain("not valid JSON");
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Search_ProviderFailure_ReturnsServiceErrorWithDetails()
    {
        SaveConfig();
        var provider = new FakeWebSearchProvider
        {
            Response = WebSearchResponse.Fail("quota exceeded", "raw-body-429")
        };

        var result = await SearchTool(provider).ExecuteAsync(
            Context(new { query = "x" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.ServiceError);
        result.ErrorMessage.Should().Contain("quota exceeded");
        result.Details.Should().Be("raw-body-429");
    }

    [Fact]
    public async Task Search_CancellationDuringProvider_PropagatesInsteadOfFailing()
    {
        SaveConfig();
        using var cts = new CancellationTokenSource();

        var tool = SearchTool(new CancellingProvider(cts));
        var act = () => tool.ExecuteAsync(Context(new { query = "x" }), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Fetch_InvalidUrl_ReturnsInvalidArguments()
    {
        SaveConfig();

        var result = await FetchTool(new FakeWebSearchProvider())
            .ExecuteAsync(Context(new { url = "file:///etc/passwd" }), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Fetch_ReturnsContentAndPassesToken()
    {
        SaveConfig();
        var provider = new FakeWebSearchProvider();

        using var cts = new CancellationTokenSource();
        var result = await FetchTool(provider).ExecuteAsync(
            Context(new { url = "https://example.com/1" }), cts.Token);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("content");
        provider.FetchedUrls.Should().ContainSingle();
        provider.LastFetchToken.Should().Be(cts.Token);
    }

    /// <summary>模拟"请求已发出后用户点了停止"：提供方在取消令牌上等待。</summary>
    private sealed class CancellingProvider : IWebSearchProvider
    {
        private readonly CancellationTokenSource _cts;

        public CancellingProvider(CancellationTokenSource cts) => _cts = cts;

        public WebSearchProviderKind Kind => WebSearchProviderKind.Tavily;
        public string DisplayName => "Cancelling";

        public async Task<WebSearchResponse> SearchAsync(WebSearchQuery query, CancellationToken ct)
        {
            _cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return WebSearchResponse.Ok([]);
        }

        public Task<WebFetchResponse> FetchAsync(string url, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
