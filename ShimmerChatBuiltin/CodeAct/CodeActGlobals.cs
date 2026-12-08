using System.Text;
using Newtonsoft.Json;
using SharperLLM.FunctionCalling;
using ShimmerChatBuiltin.FileSystem;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.CodeAct
{
    /// <summary>
    /// CodeAct 脚本内可以直接抛出的预期内失败。工具层把它翻译成结构化
    /// <see cref="ToolResult.Fail"/>，而不是当成脚本崩溃。
    /// </summary>
    public sealed class CodeActException : Exception
    {
        public CodeActException(string code, string message, string? details = null)
            : base(message)
        {
            Code = code;
            Details = details;
        }

        /// <summary>错误码（<see cref="ToolErrorCodes"/> 中的常量）。</summary>
        public string Code { get; }

        /// <summary>技术细节，写进 DebugOutput，不直接给模型。</summary>
        public string? Details { get; }
    }

    /// <summary>
    /// CodeAct 脚本的 globals 对象：脚本里可直接使用 <see cref="Tools"/>、<see cref="CallAsync"/>、
    /// <see cref="AddImageAsync"/>、<see cref="Ct"/>、<see cref="Env"/> 等成员。
    /// <para>
    /// <b>这是进程内、全权限的代码执行</b>：脚本与宿主共享同一 AppDomain，
    /// 不做沙箱。它存在的意义就是让模型组合调用已有工具、读写宿主环境，
    /// 因此这里只负责提供把手与显式错误，不试图限制脚本能力。
    /// </para>
    /// <para>
    /// <b>取消是协作式的</b>：<see cref="Ct"/> 就是本轮工具调用的令牌，会传给被调用的工具；
    /// 但 Roslyn 无法中断用户代码里的同步循环。脚本若长时间计算，必须自行调用
    /// <c>Ct.ThrowIfCancellationRequested()</c>，文档与工具描述都写明了这一点。
    /// </para>
    /// </summary>
    public sealed class CodeActGlobals
    {
        /// <summary>单次脚本最多发起多少次嵌套工具调用，防止脚本失控刷工具。</summary>
        public const int MaxNestedToolCalls = 128;

        /// <summary>单次脚本最多随结果回传多少张图像，防止消息体积失控。</summary>
        public const int MaxImages = 16;

        private readonly IReadOnlyList<IToolV2> _allTools;
        private readonly TransientEnv _transient;
        private readonly bool _imageOutputEnabled;
        private readonly CancellationToken _ct;
        private readonly string _parentCallId;
        private readonly int _roundIndex;
        private readonly IImageAttachmentService? _imageAttachments;
        private readonly List<(Tool Definition, IToolV2 Tool)> _tools = new();
        private readonly StringBuilder _output = new();
        private readonly SemaphoreSlim _toolGate = new(1, 1);
        private int _nestedCalls;

        /// <param name="transient">
        /// 本轮的 <see cref="TransientEnv"/>。传的是活引用而不是快照：
        /// 脚本在整条前生成管线结束后才执行，读到的必须是最终上下文
        /// （节点在 CodeAct 之后添加的片段、SharedState、API 选择都要可见）。
        /// </param>
        public CodeActGlobals(
            PersistentEnv env,
            IReadOnlyList<IToolV2> tools,
            TransientEnv transient,
            bool imageOutputEnabled,
            CancellationToken ct,
            string parentCallId,
            int roundIndex)
        {
            Env = env;
            _allTools = tools;
            _transient = transient;
            _imageOutputEnabled = imageOutputEnabled;
            _ct = ct;
            _parentCallId = parentCallId;
            _roundIndex = roundIndex;
            _imageAttachments = env.ImageAttachments;

            Images = new CodeActImageBag(imageOutputEnabled, env.ImageAttachments);

            BuildToolIndex();
        }

        /// <summary>持久化环境（KVData / 对话 / Agent / 服务入口）。</summary>
        public PersistentEnv Env { get; }

        public Chat Chat => Env.Chat;

        public Agent Agent => Env.Agent;

        public IKVDataService KVData => Env.KVData;

        /// <summary>本轮工具调用的取消令牌。异步调用与长循环都应使用它。</summary>
        public CancellationToken Ct => _ct;

        /// <summary>
        /// 本轮已构建的上下文片段（<see cref="TransientEnv.Fragments"/> 的活视图）。
        /// 管线在脚本执行前已走完，因此这里看到的是最终交给模型的上下文，
        /// 包括 CodeAct 节点之后添加的片段。只读视图：脚本不应改写管线状态。
        /// </summary>
        public IReadOnlyList<ContextSegment> Fragments => _transient.Fragments;

        /// <summary>
        /// 本轮节点间共享状态（<see cref="TransientEnv.SharedState"/> 的只读视图）。
        /// 每次访问都重新取 <see cref="TransientEnv.SharedState"/>：续写等场景会整体替换字典，
        /// 缓存引用会读到过期数据。需要持久化数据时请用 <see cref="KVData"/>。
        /// </summary>
        public IReadOnlyDictionary<string, object> SharedState => _transient.SharedState;

        /// <summary>
        /// 本轮生成使用的 API 设置（<see cref="TransientEnv.API"/>）。
        /// 在 <c>APISelectNode</c> 之前为 null（尚未选定），脚本应显式处理 null。
        /// </summary>
        public APISetting? Api => _transient.API;

        /// <summary>self 引用，便于脚本写成 <c>CodeAct.CallAsync(...)</c> 提高可读性。</summary>
        public CodeActGlobals CodeAct => this;

        /// <summary>本轮可调用的工具名（去重，不包含 CodeAct 自身）。</summary>
        public IReadOnlyList<string> Tools => _tools.Select(t => t.Definition.name).ToList();

        /// <summary>
        /// 返回图像容器。被调用工具产生的图像不会自动回传，
        /// 脚本需要显式 <c>Images.Add(result)</c> / <c>Images.Add(image)</c> 才会放进结果。
        /// </summary>
        public CodeActImageBag Images { get; }

        /// <summary><c>Print</c> 累积的文本；工具层会把它附在返回值之后一起交给模型。</summary>
        public string Output => _output.ToString();

        /// <summary>把文本写入工具输出（不写控制台，避免污染宿主进程的标准输出）。</summary>
        public void Print(object? value)
        {
            _output.AppendLine(value?.ToString() ?? "null");
        }

        /// <summary>查看某个工具的名称、描述与参数声明，供脚本在调用前自查。</summary>
        public string GetToolInfo(string toolName)
        {
            var (definition, _) = FindTool(toolName);

            var sb = new StringBuilder();
            sb.Append("name: ").AppendLine(definition.name);
            sb.Append("description: ").AppendLine(definition.description ?? "");

            if (definition.parameters is not { Count: > 0 })
            {
                sb.AppendLine("parameters: none");
                return sb.ToString().TrimEnd();
            }

            sb.AppendLine("parameters:");
            foreach (var (parameter, required) in definition.parameters)
            {
                sb.Append("- ").Append(parameter.name)
                    .Append(" (").Append(parameter.type)
                    .Append(required ? ", required" : ", optional").Append("): ")
                    .AppendLine(parameter.description ?? "");
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 调用本轮可用的一个工具并返回其文本结果。
        /// 工具返回 <see cref="ToolResultStatus.Failed"/> 时抛出 <see cref="CodeActException"/>，
        /// 让脚本显式处理失败，而不是把错误文本当成功继续执行。
        /// </summary>
        public async Task<string> CallAsync(string toolName, object? arguments = null)
        {
            var result = await CallToolAsync(toolName, arguments);
            if (result.Status == ToolResultStatus.Failed)
            {
                throw new CodeActException(
                    result.ErrorCode ?? ToolErrorCodes.ServiceError,
                    result.ErrorMessage ?? $"Tool '{toolName}' failed.",
                    result.Details);
            }

            return result.Content ?? string.Empty;
        }

        /// <summary>
        /// 调用本轮可用的一个工具并返回完整 <see cref="ToolResult"/>。
        /// 需要读取失败码或自行降级时使用它；工具返回的图像会自动随结果回传。
        /// </summary>
        public async Task<ToolResult> CallToolAsync(string toolName, object? arguments = null)
        {
            _ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(toolName))
                throw new CodeActException(ToolErrorCodes.InvalidArguments, "Tool name is required.");

            var (definition, tool) = FindTool(toolName);

            if (Interlocked.Increment(ref _nestedCalls) > MaxNestedToolCalls)
            {
                throw new CodeActException(
                    ToolErrorCodes.CodeExecutionError,
                    $"Nested tool call limit reached ({MaxNestedToolCalls} calls per script).");
            }

            var argumentsJson = SerializeArguments(arguments);
            var callId = $"{_parentCallId}#{_nestedCalls}";

            ToolResult result;
            await _toolGate.WaitAsync(_ct);
            try
            {
                var invocation = new ToolInvocationContext
                {
                    ToolCallId = callId,
                    ToolName = definition.name,
                    ArgumentsJson = argumentsJson,
                    RoundIndex = _roundIndex
                };

                result = tool is IToolV3 v3
                    ? await v3.ExecuteAsync(invocation, _ct)
                    : ToolResult.Ok(await tool.ExecuteAsync(argumentsJson));
            }
            finally
            {
                _toolGate.Release();
            }

            if (result.Status == ToolResultStatus.Suspended)
            {
                // 脚本的 C# 调用栈无法恢复；Consume 交互不能穿过 CodeAct。
                throw new CodeActException(
                    ToolErrorCodes.SuspensionUnsupported,
                    $"Tool '{definition.name}' requested suspension, but a CodeAct script cannot suspend. " +
                    "Call the interaction tool directly from the model loop instead.");
            }

            Env.DebugOutput.Write("CodeAct", "ToolCall",
                $"Round {_roundIndex}: '{definition.name}' (#{_nestedCalls}) " +
                $"{(result.Status == ToolResultStatus.Completed ? "completed" : $"failed: {result.ErrorCode}")}");

            // 图像不会自动进入结果：脚本必须显式 Images.Add(result) 才会回传，
            // 从而可以检查、筛选，甚至读完图像后决定不返回。
            return result;
        }

        /// <summary>
        /// 读取本地图像文件、落盘后放入 <see cref="Images"/> 容器，返回可直接写进回复的显示 URL。
        /// MIME 类型按文件头识别；显式传入 <paramref name="mimeType"/> 时必须与文件头一致。
        /// </summary>
        public async Task<string> AddImageAsync(string path, string? mimeType = null)
        {
            EnsureImageOutputEnabled();

            if (string.IsNullOrWhiteSpace(path))
                throw new CodeActException(ToolErrorCodes.InvalidArguments, "'path' is required.");

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                throw new CodeActException(ToolErrorCodes.InvalidArguments,
                    $"Invalid image path: '{path}'.", ex.ToString());
            }

            if (Directory.Exists(fullPath))
                throw new CodeActException(ToolErrorCodes.InvalidArguments,
                    $"Path is a directory, not an image file: {fullPath}");

            if (!File.Exists(fullPath))
                throw new CodeActException(ToolErrorCodes.InvalidArguments, $"File not found: {fullPath}");

            var file = new FileInfo(fullPath);
            if (file.Length == 0)
                throw new CodeActException(ToolErrorCodes.InvalidArguments, $"Image file is empty: {fullPath}");

            if (file.Length > ImageAttachmentRules.MaxBytes)
            {
                throw new CodeActException(ToolErrorCodes.InvalidArguments,
                    $"Image file is too large: {fullPath} is {file.Length} bytes, " +
                    $"the limit is {ImageAttachmentRules.MaxBytes} bytes.");
            }

            byte[] content;
            try
            {
                content = await File.ReadAllBytesAsync(fullPath, _ct);
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CodeActException(ToolErrorCodes.ServiceError,
                    $"Failed to read image file: {fullPath}", ex.ToString());
            }

            return await SaveImageAsync(content, mimeType, fullPath);
        }

        /// <summary>
        /// 把内存中的图像字节落盘后放入 <see cref="Images"/> 容器，返回显示 URL。
        /// 只接受聊天图像规则支持的格式（PNG / JPEG / WebP / GIF），格式按文件头校验。
        /// </summary>
        public async Task<string> AddImageAsync(byte[] content, string mimeType)
        {
            EnsureImageOutputEnabled();

            if (content is not { Length: > 0 })
                throw new CodeActException(ToolErrorCodes.InvalidArguments, "Image content is empty.");

            return await SaveImageAsync(content, mimeType, "<byte[]>");
        }

        private void EnsureImageOutputEnabled()
        {
            if (!_imageOutputEnabled)
            {
                throw new CodeActException(
                    ToolErrorCodes.ImageOutputDisabled,
                    "Image output is disabled for this CodeAct node. Enable it in the node properties to attach images.");
            }
        }

        private async Task<string> SaveImageAsync(byte[] content, string? declaredMimeType, string source)
        {
            if (content.Length > ImageAttachmentRules.MaxBytes)
            {
                throw new CodeActException(ToolErrorCodes.InvalidArguments,
                    $"Image is too large: {content.Length} bytes, the limit is {ImageAttachmentRules.MaxBytes} bytes.");
            }

            if (!ImageMimeDetector.TryResolve(declaredMimeType, content, out var mimeType, out var mimeError))
            {
                throw new CodeActException(ToolErrorCodes.InvalidArguments,
                    $"Invalid image in {source}: {mimeError}.");
            }

            if (_imageAttachments == null)
            {
                throw new CodeActException(ToolErrorCodes.ConfigInvalid,
                    "Image storage is unavailable in the current session, so images cannot be attached.");
            }

            if (Images.Count >= MaxImages)
            {
                throw new CodeActException(ToolErrorCodes.OutputWriteFailed,
                    $"Image limit reached: at most {MaxImages} images can be returned with one CodeAct result.");
            }

            MessageImage saved;
            try
            {
                using var stream = new MemoryStream(content, writable: false);
                // 落盘前跟随全局上传处理设置：脚本读入的任意磁盘图像 / 内存产物与
                // read_image 的 auto 语义一致，不会绕过应用的体积控制。
                // 被调用工具产物的搬运（Images.Add）不走这里，因此不会被二次压缩。
                saved = await _imageAttachments.SaveGeneratedAsync(
                    stream, mimeType, _imageAttachments.UploadProcessing, _ct);
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CodeActException(ToolErrorCodes.OutputWriteFailed,
                    $"Failed to save image from {source}.", ex.ToString());
            }

            var url = _imageAttachments.GetDisplayUrl(saved);
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new CodeActException(ToolErrorCodes.OutputWriteFailed,
                    "The image was saved but no display URL could be resolved.",
                    $"FileName={saved.FileName}, MimeType={saved.MimeType}");
            }

            Images.AddSaved(saved, url);
            return url;
        }

        private void BuildToolIndex()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var tool in _allTools)
            {
                // CodeAct 工具不进入自己的可调用列表，避免脚本递归调用自身。
                if (tool is CodeActToolV2)
                    continue;

                Tool definition;
                try
                {
                    definition = tool.GetDefinition();
                }
                catch (Exception ex)
                {
                    // 边界：第三方工具的元数据可能抛异常。记录完整错误并跳过，
                    // 不能让一个坏工具拖垮整个脚本环境。
                    Env.DebugOutput.Write("CodeAct", "ToolDefinition",
                        $"Failed to read tool definition from '{tool.GetType().FullName}': {ex}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(definition.name) || !seen.Add(definition.name))
                    continue;

                _tools.Add((definition, tool));
            }
        }

        private (Tool Definition, IToolV2 Tool) FindTool(string toolName)
        {
            foreach (var entry in _tools)
            {
                if (string.Equals(entry.Definition.name, toolName, StringComparison.Ordinal))
                    return entry;
            }

            var available = _tools.Count == 0
                ? "(none)"
                : string.Join(", ", _tools.Select(t => t.Definition.name));

            throw new CodeActException(ToolErrorCodes.InvalidArguments,
                $"Tool '{toolName}' is not available. Available tools: {available}.");
        }

        /// <summary>
        /// 字符串参数按“原始 JSON”处理，方便脚本直接写 <c>CallAsync("x", "{...}")</c>；
        /// 其它对象统一序列化成 JSON。非法 JSON 会由目标工具显式报参数错误。
        /// </summary>
        private static string SerializeArguments(object? arguments) => arguments switch
        {
            null => "{}",
            string raw when !string.IsNullOrWhiteSpace(raw) => raw,
            string => "{}",
            _ => JsonConvert.SerializeObject(arguments)
        };
    }
}
