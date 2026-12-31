using System.Text;
using Microsoft.CodeAnalysis.Scripting;
using Newtonsoft.Json;
using SharperLLM.FunctionCalling;
using ShimmerChatBuiltin.CSharpScripting;
using ShimmerChatLib;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.CodeAct
{
    /// <summary>
    /// CodeAct 版 C# 工具。与旧的 <see cref="InvokeCSharpV2"/> 并行存在：
    /// 旧工具保持原行为，本工具把“执行代码”升级为“在代码里组合调用本轮所有工具”。
    /// <para>
    /// 工具实例由 <see cref="CodeActNode"/> 创建，持有本轮 <c>TransientEnv.Tools</c> 的
    /// <b>活列表引用</b>：执行时枚举，因此同一条前生成管线里后添加的工具也可见；
    /// 同时持有本轮 <see cref="TransientEnv"/>，脚本可读取已构建的执行上下文。
    /// 不实现 <see cref="IAutoCreateToolV2"/>——通用工具节点拿不到本轮环境，
    /// 让它出现在工具预设里只会得到一个无法工作的工具。
    /// </para>
    /// <para>
    /// <b>安全边界</b>：脚本在宿主进程内全权限执行，没有沙箱。这是 CodeAct 的设计前提，
    /// 不是配置项；需要隔离时不要把本节点加进生成树。
    /// </para>
    /// </summary>
    public sealed class CodeActToolV2 : IToolV2, IToolV3
    {
        /// <summary>暴露给模型的工具名。</summary>
        public const string ToolName = "codeact_csharp";

        /// <summary>返回给模型的文本上限；超出部分显式截断并标注。</summary>
        public const int MaxResultChars = 64_000;

        private static readonly string[] DefaultImports =
        [
            .. CSharpScriptRunner.BaseImports,
            "ShimmerChatBuiltin.CodeAct"
        ];

        private readonly IReadOnlyList<IToolV2> _availableTools;
        private readonly PersistentEnv _env;
        private readonly TransientEnv _transient;
        private readonly bool _imageOutputEnabled;

        /// <param name="transient">
        /// 本轮的 <see cref="TransientEnv"/>，脚本通过 Fragments / SharedState / Api 读取。
        /// 传活引用：脚本执行时再取，才能看到 CodeAct 节点之后构建的上下文。
        /// </param>
        public CodeActToolV2(
            IReadOnlyList<IToolV2> availableTools,
            PersistentEnv env,
            TransientEnv transient,
            bool imageOutputEnabled = true)
        {
            _availableTools = availableTools;
            _env = env;
            _transient = transient;
            _imageOutputEnabled = imageOutputEnabled;
        }

        public Tool GetDefinition()
        {
            var available = DescribeAvailableTools();

            return new Tool
            {
                name = ToolName,
                description =
                    "Execute a complete C# script in-process with access to the current conversation environment. " +
                    "Top-level statements are allowed. Top-level using var / await using var declarations are " +
                    "supported and dispose their resources when the script completes. Inside the script:\n" +
                    "- await CallAsync(\"tool_name\", new { arg = value }) invokes a tool and returns its text result; " +
                    "it throws CodeActException when the tool reports a failure.\n" +
                    "- await CallToolAsync(\"tool_name\", args) returns the full ToolResult (Status / ErrorCode / Content) " +
                    "without throwing on tool failure.\n" +
                    "- Tools lists callable tool names; GetToolInfo(\"name\") shows a tool's description and parameters.\n" +
                    "- Images is the result image container. Tool images are NOT added automatically: after " +
                    "var r = await CallToolAsync(...), call Images.Add(r) or Images.Add(r.Images); " +
                    "Images.Add(image) also accepts a single MessageImage. Only images in Images are returned with this result.\n" +
                    (this._imageOutputEnabled
                        ? "- await AddImageAsync(\"C:\\\\path.png\") or AddImageAsync(byte[] bytes, \"image/png\") saves an image " +
                          "and adds it to Images, returning its display URL.\n"
                        : "- Image output is disabled for this tool: Images.Add(...) and AddImageAsync(...) throw.\n") +
                    "- Ct is this round's cancellation token; pass it to async calls and call Ct.ThrowIfCancellationRequested() " +
                    "inside long loops (cancellation of synchronous user code cannot be forced by the host).\n" +
                    "- For an external command that must be interruptible, prefer the dedicated shell tools " +
                    "(run_cmd / run_windows_powershell / run_powershell / run_bash) when available: they kill " +
                    "the whole process tree on cancellation. A raw Process.Start in a script does not observe " +
                    "Ct by itself.\n" +
                    "- Env, Chat, Agent and KVData expose the current session. Fragments, SharedState and Api expose this " +
                    "round's already-built execution context: the context segments (Message / From / Metadata), the node " +
                    "shared state and the selected API setting (Api is null when no APISelectNode ran). Print(value) appends " +
                    "a line to the tool output.\n" +
                    "The value of the last expression is returned to you; stdout printed via Print is appended after it.\n" +
                    $"Available tools: {available}",
                parameters =
                [
                    (new ToolParameter
                    {
                        name = "code",
                        type = ParameterType.String,
                        description = "Complete C# script to execute. Top-level statements, using var / await using var " +
                                      "declarations and top-level await are allowed; " +
                                      "the value of the last expression is returned."
                    }, true),
                    (new ToolParameter
                    {
                        name = "using",
                        type = ParameterType.String,
                        description = "Optional comma-separated namespaces added to the default imports " +
                                      "(System, System.IO, System.Linq, System.Text, System.Threading, " +
                                      "System.Threading.Tasks, Newtonsoft.Json, ShimmerChatLib, ShimmerChatLib.Generation, " +
                                      "ShimmerChatLib.Interface and SharperLLM.Util)."
                    }, false)
                ]
            };
        }

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<CodeActArguments>(out var arguments, out var argumentError)
                || arguments == null)
            {
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                    argumentError ?? "Invalid arguments for codeact_csharp.");
            }

            var code = arguments.code;
            if (string.IsNullOrWhiteSpace(code))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'code' is required and must not be empty.");

            var imports = CSharpScriptRunner.ParseImports(arguments.@using);
            var options = CSharpScriptRunner.CreateOptions(DefaultImports.Concat(imports));
            var compilation = CSharpScriptRunner.Compile(code, options, typeof(CodeActGlobals), ct);

            if (compilation.Script == null)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.CodeCompilationError,
                    "C# code failed to compile:\n" + compilation.ErrorMessage,
                    compilation.ErrorDetails);
            }

            try
            {
                var script = compilation.Script;
                var globals = new CodeActGlobals(
                    _env,
                    _availableTools,
                    _transient,
                    _imageOutputEnabled,
                    ct,
                    context.ToolCallId,
                    context.RoundIndex);

                var state = await script.RunAsync(globals, ct);
                var returnValue = await UnwrapAsync(state.ReturnValue, ct);

                var content = ComposeContent(returnValue, globals);
                return ToolResult.Ok(
                    content,
                    globals.Images.Items is { Count: > 0 } images ? images : null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户/宿主取消：交给执行节点按取消处理，绝不伪装成工具失败继续下一轮。
                throw;
            }
            catch (CompilationErrorException ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.CodeCompilationError,
                    "C# code failed to compile:\n" +
                    CSharpScriptRunner.Shorten(ex.Message, CSharpScriptRunner.MaxCompilationMessageChars),
                    ex.Diagnostics != null
                        ? string.Join("\n", ex.Diagnostics.Select(d => d.ToString()))
                        : ex.ToString());
            }
            catch (CodeActException ex)
            {
                return ToolResult.Fail(ex.Code, ex.Message, ex.Details);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.CodeExecutionError,
                    $"C# code threw {ex.GetType().Name}: {ex.Message}",
                    ex.ToString());
            }
        }

        private string ComposeContent(object? returnValue, CodeActGlobals globals)
        {
            var builder = new StringBuilder();

            var formatted = FormatReturnValue(returnValue);
            if (formatted.Length > 0)
                builder.Append(formatted);

            var output = globals.Output;
            if (output.Length > 0)
            {
                if (builder.Length > 0)
                    builder.AppendLine().AppendLine();

                builder.AppendLine("[stdout]");
                builder.Append(output.TrimEnd());
            }

            if (builder.Length == 0)
                builder.Append("Code executed successfully (no output).");

            // 脚本可以用 Substring 按 UTF-16 码元截断外部文本，留下未配对的代理项；
            // 这种字符串无法编码为 UTF-8/BSON，必须在返回给宿主前规范为合法文本。
            var content = UnicodeText.ReplaceUnpairedSurrogates(builder.ToString(), out var replaced);
            if (replaced > 0)
            {
                _env.DebugOutput.Write("CodeAct", "Unicode",
                    $"Script result contained {replaced} unpaired UTF-16 surrogate(s); replaced with U+FFFD.");
            }

            if (content.Length <= MaxResultChars)
                return content;

            // 截断点不能落在代理对中间，否则宿主持久化时仍会得到非法 UTF-16。
            var cut = MaxResultChars;
            if (cut > 0 && char.IsHighSurrogate(content[cut - 1]) && char.IsLowSurrogate(content[cut]))
                cut--;

            return content[..cut] +
                   $"\n[output truncated: {content.Length} chars total, limit is {MaxResultChars}]";
        }

        private string FormatReturnValue(object? value)
        {
            if (value == null)
                return string.Empty;

            if (value is string text)
                return text;

            try
            {
                return JsonConvert.SerializeObject(value, Formatting.Indented);
            }
            catch (Exception ex)
            {
                // 返回值序列化失败不影响脚本本身的成功；留痕后退回 ToString，
                // 避免把“格式化失败”误报成脚本执行失败。
                _env.DebugOutput.Write("CodeAct", "ResultFormat",
                    $"Failed to JSON-serialize script return value of type '{value.GetType().FullName}': {ex}");
                return value.ToString() ?? string.Empty;
            }
        }

        /// <summary>
        /// 脚本最后一条表达式可能是未 await 的 Task（模型经常忘记 await）。
        /// 这里把它补齐并取出结果，避免把 "System.Threading.Tasks.Task`1[...]" 当返回值。
        /// </summary>
        private static async Task<object?> UnwrapAsync(object? value, CancellationToken ct)
        {
            if (value is not Task task)
                return value;

            await task.WaitAsync(ct);

            var type = task.GetType();
            if (!type.IsGenericType)
                return null;

            return type.GetProperty("Result")?.GetValue(task);
        }

        private string DescribeAvailableTools()
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var tool in _availableTools)
            {
                if (tool is CodeActToolV2)
                    continue;

                try
                {
                    var name = tool.GetDefinition().name;
                    if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                        names.Add(name);
                }
                catch (Exception ex)
                {
                    _env.DebugOutput.Write("CodeAct", "ToolDefinition",
                        $"Failed to read tool definition from '{tool.GetType().FullName}': {ex}");
                }
            }

            return names.Count == 0 ? "(none)" : string.Join(", ", names);
        }

        private sealed class CodeActArguments
        {
            public string? code { get; set; }

            // JSON 参数名是 "using"；C# 保留字用 @ 前缀即可让 Newtonsoft 正常匹配。
            public string? @using { get; set; }
        }
    }
}
