using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Newtonsoft.Json;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin
{
    /// <summary>
    /// 用 Roslyn 执行一段 C# 表达式。实现 <see cref="IToolV3"/>：
    /// 编译错误与运行期异常分别映射到 <see cref="ToolErrorCodes.CodeCompilationError"/> /
    /// <see cref="ToolErrorCodes.CodeExecutionError"/>，并附带技术细节；
    /// 本轮取消令牌传给 Roslyn（协作式：编译与 await 点可被中断，同步死循环无法中断）。
    /// </summary>
    public class InvokeCSharpV2 : IAutoCreateToolV2, IToolV3
    {
        public static string NameKey => "tool.eval_csharp";
        public static string DescriptionKey => "tool.eval_csharp.desc";
        public static string[] CategoryKeys => ["category.code"];

        public static IAutoCreateToolV2 Create(PersistentEnv env) => new InvokeCSharpV2();

        public Tool GetDefinition() => new()
        {
            description = "Eval Csharp using CSharpScript.EvaluateAsync",
            name = "EvalCsharp",
            parameters =
            [
                (new ToolParameter { name = "code", type = ParameterType.String, description = "C# expression to eval. with `#r` to load assembly." }, true),
                (new ToolParameter { name = "using", type = ParameterType.String, description = "Namespaces separated by comma." }, true)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<EvalArguments>(out var arguments, out var argumentError) ||
                arguments == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            if (string.IsNullOrWhiteSpace(arguments.code))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'code' is required.");

            var scriptOptions = ScriptOptions.Default;
            if (!string.IsNullOrWhiteSpace(arguments.@using))
                scriptOptions = scriptOptions.WithImports(arguments.@using.Split(',').Select(s => s.Trim()));

            try
            {
                var value = await CSharpScript.EvaluateAsync<dynamic>(
                    arguments.code,
                    scriptOptions,
                    globals: null,
                    globalsType: null,
                    cancellationToken: ct);

                return ToolResult.Ok(value?.ToString() ?? "null");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户取消：交给执行节点中止本轮，不能伪装成脚本错误。
                throw;
            }
            catch (CompilationErrorException ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.CodeCompilationError,
                    $"C# compilation failed: {ex.Message}",
                    ex.Diagnostics.ToString());
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.CodeExecutionError,
                    $"C# execution failed: {ex.Message}",
                    ex.ToString());
            }
        }

        private sealed class EvalArguments
        {
            public string? code { get; set; }

            [JsonProperty("using")]
            public string? @using { get; set; }
        }
    }
}
