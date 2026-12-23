using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;

namespace ShimmerChatBuiltin.Shell;

/// <summary>
/// 等待一个因 timeout_strategy=wait_for_ai 而保留在后台的 Shell 运行。
/// 进程退出则返回最终退出码与输出并移除登记；等待再次超时则保留进程并返回同一个 run_id。
/// </summary>
public sealed class ShellWaitTool : IAutoCreateToolV2, IToolV3
{
    public const string ToolName = "shell_wait";

    public static string NameKey => "tool.shell_wait";
    public static string DescriptionKey => "tool.shell_wait.desc";
    public static string[] CategoryKeys => ["category.shell"];

    public ShellWaitTool() { }

    public static IAutoCreateToolV2 Create(PersistentEnv env) => new ShellWaitTool();

    public Tool GetDefinition() => new()
    {
        name = ToolName,
        description =
            "Wait for a Shell run that was left running by timeout_strategy='wait_for_ai'. " +
            "If it finishes within timeout_seconds its exit code and output are returned and the run is removed; " +
            "if it is still running, TOOL_TIMEOUT is returned with the same run_id so you can continue waiting " +
            "or call shell_terminate.",
        parameters =
        [
            (new ToolParameter
            {
                name = "run_id",
                type = ParameterType.String,
                description = "The run_id returned by the timed-out shell tool call."
            }, true),
            (new ToolParameter
            {
                name = "timeout_seconds",
                type = ParameterType.Number,
                description = "Required timeout in seconds (1-86400) for how long to wait before returning again."
            }, true)
        ]
    };

    public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!context.TryGetArguments<WaitInput>(out var args, out var argumentError) || args == null)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                argumentError ?? "Invalid arguments for shell_wait.");

        var runId = args.run_id?.Trim();
        if (string.IsNullOrWhiteSpace(runId))
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'run_id' is required.");

        if (args.timeout_seconds is not int timeoutSeconds)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'timeout_seconds' is required.");
        if (timeoutSeconds <= 0 || timeoutSeconds > 86_400)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                "'timeout_seconds' must be between 1 and 86400.");

        if (!ShellRunRegistry.TryGet(runId, out var run) || run == null)
            return ToolResult.Fail(ToolErrorCodes.TargetNotFound,
                $"Shell run '{runId}' was not found. It may have already been completed, terminated, " +
                "collected, or the application may have restarted.");

        var result = await run.WaitAsync(timeoutSeconds, ct);
        if (result.Completed)
        {
            var content = ShellToolBase.ComposeContent(result.ExitCode, result.Stdout, result.Stderr);
            ShellRunRegistry.Remove(run);
            run.Dispose();
            return ToolResult.Ok($"Shell run {run.Id} completed.\n\n{content}");
        }

        return ToolResult.Fail(ToolErrorCodes.Timeout,
            $"{run.ShellDisplayName} run {run.Id} is still running after waiting {timeoutSeconds}s. " +
            $"Call shell_wait again with run_id '{run.Id}' to continue waiting, or call shell_terminate " +
            $"with that run_id to stop it.\n\n" +
            ShellToolBase.BuildCapturedOutput(result.Stdout, result.Stderr));
    }

    private sealed class WaitInput
    {
        public string? run_id { get; set; }
        public int? timeout_seconds { get; set; }
    }
}
