using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Newtonsoft.Json;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.CSharpScripting
{
    internal sealed record CSharpScriptCompilation(
        Script<object>? Script,
        string? ErrorMessage,
        string? ErrorDetails);

    /// <summary>
    /// 前/后生成 C# 节点与 CodeAct 工具共用的 Roslyn Scripting 基础设施。
    /// 编译选项、默认程序集引用和顶层 using 声明预处理只在这里维护一份。
    /// </summary>
    internal static class CSharpScriptRunner
    {
        public const int MaxCompilationMessageChars = 8_000;

        /// <summary>
        /// 直接执行节点与 CodeAct 共用的默认导入。CodeAct 在此基础上额外导入自身命名空间。
        /// </summary>
        public static readonly IReadOnlyList<string> BaseImports =
        [
            "System",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Text",
            "System.Threading",
            "System.Threading.Tasks",
            "Newtonsoft.Json",
            "ShimmerChatLib",
            "ShimmerChatLib.Generation",
            "ShimmerChatLib.Interface",
            "SharperLLM.Util"
        ];

        public static IReadOnlyList<string> ParseImports(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return [];

            return raw
                .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        public static ScriptOptions CreateOptions(IEnumerable<string> imports)
        {
            var options = ScriptOptions.Default
                .WithOptimizationLevel(OptimizationLevel.Release)
                .AddImports(imports);

            // ScriptOptions.Default 已带一套基础引用；只补缺失的宿主程序集，按文件路径去重，
            // 避免"同一程序集引用两次"导致编译错误。
            var existing = new HashSet<string>(
                options.MetadataReferences.Select(r => r.Display ?? ""),
                StringComparer.OrdinalIgnoreCase);

            Assembly[] assemblies =
            [
                typeof(object).Assembly,
                typeof(Enumerable).Assembly,
                typeof(Task).Assembly,
                typeof(StringBuilder).Assembly,
                typeof(JsonConvert).Assembly,
                typeof(PreGenerationEnv).Assembly,
                typeof(CSharpScriptRunner).Assembly,

                // 脚本要读 Fragments 里的 ChatMessage / PromptBuilder.From，
                // 因此 SharperLLM.Util 既进默认导入，也必须有对应的元数据引用。
                typeof(SharperLLM.Util.ChatMessage).Assembly,

                // 常用 BCL 程序集：ScriptOptions.Default 不保证包含它们，
                // 缺引用时脚本会得到“找不到类型”的编译错误。
                typeof(System.Net.Http.HttpClient).Assembly,
                typeof(System.Text.Json.JsonSerializer).Assembly,
                typeof(System.Text.RegularExpressions.Regex).Assembly,
                typeof(System.Diagnostics.Process).Assembly,
                typeof(System.Security.Cryptography.SHA256).Assembly,
                typeof(System.IO.Compression.ZipFile).Assembly,
                typeof(System.Xml.Linq.XDocument).Assembly,
                typeof(System.Xml.XmlDocument).Assembly,
                typeof(System.Collections.Concurrent.ConcurrentDictionary<,>).Assembly
            ];

            foreach (var assembly in assemblies)
            {
                var location = assembly.Location;
                if (string.IsNullOrEmpty(location) || !existing.Add(location))
                    continue;

                options = options.AddReferences(assembly);
            }

            return options;
        }

        /// <summary>
        /// 预处理并编译脚本。返回 <see cref="CSharpScriptCompilation.Script"/> 为 null
        /// 时表示编译失败；错误文本已按给用户/模型的上限截断，完整诊断在 ErrorDetails。
        /// 真正的调用方取消会以 <see cref="OperationCanceledException"/> 上抛。
        /// </summary>
        public static CSharpScriptCompilation Compile(
            string code,
            ScriptOptions options,
            Type globalsType,
            CancellationToken ct)
        {
            var prepared = CSharpScriptPreprocessor.Prepare(code);

            Script<object>? script = null;
            List<Diagnostic>? primaryErrors = null;
            List<Diagnostic>? reportedErrors = null;
            string[] candidates = prepared.FallbackCode == null
                ? [prepared.PrimaryCode]
                : [prepared.PrimaryCode, prepared.FallbackCode];

            try
            {
                for (var i = 0; i < candidates.Length; i++)
                {
                    var candidateScript = CSharpScript.Create<object>(
                        candidates[i], options, globalsType);

                    var diagnostics = candidateScript.Compile(ct);
                    var errors = diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .ToList();

                    if (errors.Count == 0)
                    {
                        script = candidateScript;
                        break;
                    }

                    if (i == 0)
                    {
                        primaryErrors = errors;
                        reportedErrors = errors;

                        // 预处理把末表达式改写成 return 表达式时，void 表达式会报 CS0029；
                        // 只有这时才需要退回普通表达式语句的版本。其它编译错误不再重试。
                        if (!prepared.HasFallback || !errors.Any(d => d.Id == "CS0029"))
                            break;
                    }
                    else if (errors.Count < primaryErrors!.Count)
                    {
                        reportedErrors = errors;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new CSharpScriptCompilation(
                    null,
                    $"Failed to create the C# script: {ex.Message}",
                    ex.ToString());
            }

            if (script != null)
                return new CSharpScriptCompilation(script, null, null);

            var finalErrors = reportedErrors ?? [];
            var full = string.Join("\n", finalErrors.Select(d => d.ToString()));
            var message = string.Join("\n", finalErrors.Select(d => d.ToString()));
            return new CSharpScriptCompilation(
                null,
                Shorten(message, MaxCompilationMessageChars),
                full);
        }

        public static string Shorten(string text, int maxChars) =>
            text.Length <= maxChars ? text : text[..maxChars] + $"\n[...truncated, {text.Length} chars total]";
    }
}
