using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.CSharpScripting
{
    /// <summary>
    /// 前生成 C# 执行节点：在节点树当前位置直接运行一段可信 C# 脚本，
    /// 脚本通过 <see cref="PreGenerationScriptGlobals"/> 读写本轮前生成环境。
    /// 脚本在宿主进程内以全权限执行，没有沙箱。
    /// </summary>
    [NodeInfo("node.csharp_script",
        Icon = "C#",
        Color = "var(--node-tool)",
        CategoryKeys = ["category.code", "category.tool"],
        DescriptionKey = "node.csharp_script.desc")]
    public class CSharpScriptNode : IPreGenerationNode
    {
        [NodeProperty("prop.csharp_script.code",
            HintKey = "prop.csharp_script.code.hint", MultiLine = true, Order = 10)]
        public string Code { get; set; } = "";

        [NodeProperty("prop.csharp_script.usings",
            HintKey = "prop.csharp_script.usings.hint", Order = 20)]
        public string Usings { get; set; } = "";

        public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
        {
            var ct = context.CancellationToken;
            ct.ThrowIfCancellationRequested();

            var loc = context.Env.Persistent.LocService;
            if (string.IsNullOrWhiteSpace(Code))
            {
                return NodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.csharp_script_code_empty"]);
            }

            var globals = new PreGenerationScriptGlobals(
                context.Env,
                ct,
                context.CurrentNodeId,
                context.CurrentNodeName);

            var compilation = CSharpScriptRunner.Compile(
                Code,
                CSharpScriptNodeSupport.BuildOptions(Usings),
                typeof(PreGenerationScriptGlobals),
                ct);

            if (compilation.Script == null)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.CSharpScriptCompileError,
                    CSharpScriptNodeSupport.CompileErrorMessage(loc, compilation),
                    compilation.ErrorDetails);
            }

            try
            {
                await compilation.Script.RunAsync(globals, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.CSharpScriptRuntimeError,
                    CSharpScriptNodeSupport.RuntimeErrorMessage(loc, ex),
                    ex.ToString());
            }

            return NodeResult.SuccessResult();
        }
    }
}
