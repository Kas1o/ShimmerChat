using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.CSharpScripting
{
    /// <summary>
    /// 后生成 C# 执行节点：在节点树当前位置直接运行一段可信 C# 脚本，
    /// 脚本通过 <see cref="PostGenerationScriptGlobals"/> 读写本轮响应、对话与循环控制状态。
    /// 脚本在宿主进程内以全权限执行，没有沙箱。
    /// </summary>
    [NodeInfo("node.post_csharp_script",
        Icon = "C#",
        Color = "var(--node-tool)",
        CategoryKeys = ["category.post", "category.code"],
        DescriptionKey = "node.post_csharp_script.desc")]
    public class PostCSharpScriptNode : IPostGenerationNode
    {
        [NodeProperty("prop.post_csharp_script.code",
            HintKey = "prop.post_csharp_script.code.hint", MultiLine = true, Order = 10)]
        public string Code { get; set; } = "";

        [NodeProperty("prop.post_csharp_script.usings",
            HintKey = "prop.post_csharp_script.usings.hint", Order = 20)]
        public string Usings { get; set; } = "";

        public async Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context)
        {
            var ct = context.CancellationToken;
            ct.ThrowIfCancellationRequested();

            var loc = context.Env.Persistent.LocService;
            if (string.IsNullOrWhiteSpace(Code))
            {
                return PostNodeResult.Failure(
                    NodeErrorCodes.ParameterError,
                    loc["node_err.csharp_script_code_empty"]);
            }

            var globals = new PostGenerationScriptGlobals(context.Env, ct);

            var compilation = CSharpScriptRunner.Compile(
                Code,
                CSharpScriptNodeSupport.BuildOptions(Usings),
                typeof(PostGenerationScriptGlobals),
                ct);

            if (compilation.Script == null)
            {
                return PostNodeResult.Failure(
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
                return PostNodeResult.Failure(
                    NodeErrorCodes.CSharpScriptRuntimeError,
                    CSharpScriptNodeSupport.RuntimeErrorMessage(loc, ex),
                    ex.ToString());
            }

            return PostNodeResult.SuccessResult();
        }
    }
}
