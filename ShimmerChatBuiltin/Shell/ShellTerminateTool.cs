using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Shell;

/// <summary>
/// 终止一个因 timeout_strategy=wait_for_ai 而保留在后台的 Shell 运行（整个进程树）。
/// 如果进程在确认前已经自行结束，则返回它的最终退出码与输出。
/// </summary>
public sealed class ShellTerminateTool : IAutoCreateToolV2, IToolV3
{
    public const string ToolName = "shell_terminate";

    public static string NameKey => "tool.shell_terminate";
    public static string DescriptionKey => "tool.shell_terminate.desc";
    public static string[] CategoryKeys => ["category.shell"];

    public ShellTerminateTool() { }

    public static IAutoCreateToolV2 Create(PersistentEnv env) => new ShellTerminateTool();

    public Tool GetDefinition() => new()
    {
        name = ToolName,
        description =
            "Terminate the whole process tree of a Shell run left running by timeout_strategy='wait_for_ai' " +
            "and return its captured output and exit code. If the run already finished, returns that final result.",
        parameters =
        [
            (new ToolParameter
            {
                name = "run_id",
                type = ParameterType.String,
                description = "The run_id returned by the timed-out shell tool call."
            }, true)
        ]
    };

    public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!context.TryGetArguments<TerminateInput>(out var args, out var argumentError) || args == null)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                argumentError ?? "Invalid arguments for shell_terminate.");

        var runId = args.run_id?.Trim();
        if (string.IsNullOrWhiteSpace(runId))
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'run_id' is required.");

        if (!ShellRunRegistry.TryGet(runId, out var run) || run == null)
            return ToolResult.Fail(ToolErrorCodes.TargetNotFound,
                $"Shell run '{runId}' was not found. It may have already been completed, terminated, " +
                "collected, or the application may have restarted.");

        var result = await run.TerminateAsync();
        if (!result.Succeeded)
        {
            return ToolResult.Fail(ToolErrorCodes.ServiceError,
                $"Failed to terminate shell run {run.Id}: {result.Error}");
        }

        var content = ShellToolBase.ComposeContent(result.ExitCode, result.Stdout, result.Stderr);
        var prefix = result.AlreadyExited
            ? $"Shell run {run.Id} had already exited before termination."
            : $"Shell run {run.Id} was terminated; the whole process tree was killed.";

        ShellRunRegistry.Remove(run);
        run.Dispose();
        return ToolResult.Ok($"{prefix}\n\n{content}");
    }

    private sealed class TerminateInput
    {
        public string? run_id { get; set; }
    }
}
