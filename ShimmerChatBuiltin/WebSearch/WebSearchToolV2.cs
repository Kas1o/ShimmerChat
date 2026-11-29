using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.WebSearch
{
    /// <summary>
    /// 联网搜索工具。搜索参数（条数 / 是否取正文 / 截断长度）统一来自设置面板中的全局配置，
    /// 节点只覆盖"用哪个提供方"。
    /// <para>
    /// 实现 <see cref="IToolV3"/>：取消令牌一路传到提供方的 HTTP 请求，
    /// 用户停止生成时请求会被真正取消，而不是转成一条"搜索失败"的工具结果。
    /// 预期内的失败（参数、配置、服务方错误）返回结构化 <see cref="ToolResult.Fail"/>。
    /// </para>
    /// </summary>
    public sealed class WebSearchToolV2 : IAutoCreateToolV2, IToolV3
    {
        /// <summary>模型单次调用可请求的结果条数上限</summary>
        private const int MaxResultsCap = WebSearchConfigManager.MaxMaxResults;

        private readonly IKVDataService _kvData;
        private readonly WebSearchProviderKind _providerOverride;
        private readonly Func<WebSearchConfig, WebSearchProviderKind, WebSearchProviderResolution> _resolveProvider;

        public static string NameKey => "tool.web_search";
        public static string DescriptionKey => "tool.web_search.desc";
        public static string[] CategoryKeys => ["category.web_search", "category.content"];

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new WebSearchToolV2(env.KVData, WebSearchProviderKind.FromSettings);

        public WebSearchToolV2(IKVDataService kvData, WebSearchProviderKind providerOverride)
            : this(kvData, providerOverride,
                static (config, kind) => WebSearchProviderFactory.Resolve(config, kind))
        {
        }

        /// <summary>测试接缝：允许注入提供方解析（避免真实 HTTP）。</summary>
        internal WebSearchToolV2(
            IKVDataService kvData,
            WebSearchProviderKind providerOverride,
            Func<WebSearchConfig, WebSearchProviderKind, WebSearchProviderResolution> resolveProvider)
        {
            _kvData = kvData;
            _providerOverride = providerOverride;
            _resolveProvider = resolveProvider;
        }

        public Tool GetDefinition() => new()
        {
            name = "web_search",
            description =
                "Search the live web and return ranked results (title, URL, snippet, and page content when enabled). " +
                "Use it for current events, recent releases, or any fact that may have changed after the training cutoff.",
            parameters =
            [
                (new ToolParameter
                {
                    name = "query",
                    type = ParameterType.String,
                    description = "The search query. Search-engine operators such as site:, quotes and -term are supported."
                }, true),
                (new ToolParameter
                {
                    name = "max_results",
                    type = ParameterType.Number,
                    description = $"Maximum number of results to return. Optional, defaults to the configured value (max {MaxResultsCap})."
                }, false)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<SearchInput>(out var arguments, out var argumentError) ||
                arguments == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            if (string.IsNullOrWhiteSpace(arguments.query))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'query' is required.");

            var (config, configError) = WebSearchConfigManager.Load(_kvData);
            if (config == null)
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    "Web search configuration is invalid.",
                    configError);

            var resolution = _resolveProvider(config, _providerOverride);
            if (resolution.Provider == null)
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    WebSearchProviderFactory.DescribeResolutionError(resolution));

            var maxResults = arguments.max_results is > 0
                ? Math.Min(arguments.max_results.Value, MaxResultsCap)
                : config.MaxResults;

            var query = new WebSearchQuery
            {
                Query = arguments.query.Trim(),
                MaxResults = maxResults,
                IncludeContent = config.IncludeContent,
                MaxContentChars = config.MaxContentChars,
                Language = string.IsNullOrWhiteSpace(config.Language) ? null : config.Language.Trim(),
                Country = string.IsNullOrWhiteSpace(config.Country) ? null : config.Country.Trim()
            };

            var response = await resolution.Provider.SearchAsync(query, ct);
            if (!response.Success)
                return ToolResult.Fail(
                    ToolErrorCodes.ServiceError,
                    $"Web search failed: {response.Error}",
                    response.ErrorDetails);

            if (response.Results.Count == 0)
                return ToolResult.Ok($"No web search results found for \"{query.Query}\".");

            return ToolResult.Ok(WebSearchFormatter.FormatResults(
                response, query.Query, resolution.Provider.DisplayName, config.MaxContentChars));
        }

        private sealed class SearchInput
        {
            public string? query { get; set; }
            public int? max_results { get; set; }
        }
    }

    /// <summary>
    /// 网页抓取工具：把单个 URL 的正文取回来（走提供方的抓取接口，不由本进程直接访问目标站点）。
    /// 只有支持抓取的提供方才会被加入工具列表，见 <see cref="WebSearchProviderCatalog"/>。
    /// 实现 <see cref="IToolV3"/>，取消令牌直达提供方的 HTTP 请求。
    /// </summary>
    public sealed class WebFetchToolV2 : IAutoCreateToolV2, IToolV3
    {
        private readonly IKVDataService _kvData;
        private readonly WebSearchProviderKind _providerOverride;
        private readonly Func<WebSearchConfig, WebSearchProviderKind, WebSearchProviderResolution> _resolveProvider;

        public static string NameKey => "tool.web_fetch";
        public static string DescriptionKey => "tool.web_fetch.desc";
        public static string[] CategoryKeys => ["category.web_search", "category.content"];

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new WebFetchToolV2(env.KVData, WebSearchProviderKind.FromSettings);

        public WebFetchToolV2(IKVDataService kvData, WebSearchProviderKind providerOverride)
            : this(kvData, providerOverride,
                static (config, kind) => WebSearchProviderFactory.Resolve(config, kind))
        {
        }

        /// <summary>测试接缝：允许注入提供方解析（避免真实 HTTP）。</summary>
        internal WebFetchToolV2(
            IKVDataService kvData,
            WebSearchProviderKind providerOverride,
            Func<WebSearchConfig, WebSearchProviderKind, WebSearchProviderResolution> resolveProvider)
        {
            _kvData = kvData;
            _providerOverride = providerOverride;
            _resolveProvider = resolveProvider;
        }

        public Tool GetDefinition() => new()
        {
            name = "web_fetch",
            description =
                "Fetch the text content of a single web page by URL, returned as markdown. " +
                "Use it after web_search to read a result in full.",
            parameters =
            [
                (new ToolParameter
                {
                    name = "url",
                    type = ParameterType.String,
                    description = "The absolute http(s) URL of the page to fetch."
                }, true)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<FetchInput>(out var arguments, out var argumentError) ||
                arguments == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            if (string.IsNullOrWhiteSpace(arguments.url))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'url' is required.");

            var url = arguments.url.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"'url' must be an absolute http(s) URL, got '{url}'.");
            }

            var (config, configError) = WebSearchConfigManager.Load(_kvData);
            if (config == null)
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    "Web search configuration is invalid.",
                    configError);

            var resolution = _resolveProvider(config, _providerOverride);
            if (resolution.Provider == null)
                return ToolResult.Fail(
                    ToolErrorCodes.ConfigInvalid,
                    WebSearchProviderFactory.DescribeResolutionError(resolution));

            var response = await resolution.Provider.FetchAsync(url, ct);
            if (!response.Success)
                return ToolResult.Fail(
                    ToolErrorCodes.ServiceError,
                    $"Web fetch failed: {response.Error}",
                    response.ErrorDetails);

            return ToolResult.Ok(WebSearchFormatter.FormatFetch(response, config.MaxFetchChars));
        }

        private sealed class FetchInput
        {
            public string? url { get; set; }
        }
    }
}
