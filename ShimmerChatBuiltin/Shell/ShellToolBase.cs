using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Shell;

/// <summary>
/// 独立 Shell 工具（cmd / Windows PowerShell / PowerShell / bash）共用的执行骨架。
/// 每个具体工具固定一种 Shell 可执行文件，不提供模型可切换的 shell 参数。
/// <para>
/// 它们与 CodeAct 一样是宿主进程内的全权限能力，没有沙箱。取消令牌触发时调用
/// <c>Kill(entireProcessTree: true)</c>，然后由执行节点把取消继续向上传播。
/// 每次调用必须由 AI 给出 <c>timeout_seconds</c>；超时策略默认 abort（杀进程树并返回
/// <see cref="ToolErrorCodes.Timeout"/>），也可选 wait_for_ai：保留进程并返回 run_id，
/// 由后续 <c>shell_wait</c> / <c>shell_terminate</c> 工具确认继续或终止。
/// </para>
/// </summary>
public abstract class ShellToolBase : IToolV3, IToolWithCompanions
{
    internal const int MaxOutputCharsPerStream = 64_000;
    internal static readonly TimeSpan KillWaitLimit = TimeSpan.FromSeconds(5);

    public const string TimeoutStrategyAbort = "abort";
    public const string TimeoutStrategyWaitForAi = "wait_for_ai";

    private readonly IDebugOutputService? _debugOutput;

    protected ShellToolBase() { }

    protected ShellToolBase(IDebugOutputService? debugOutput)
    {
        _debugOutput = debugOutput;
    }

    /// <summary>模型可见的工具名，例如 run_cmd。</summary>
    protected abstract string ToolName { get; }

    /// <summary>用于取消/超时日志中的可读 Shell 名称，例如 cmd.exe。</summary>
    protected abstract string ShellDisplayName { get; }

    /// <summary>工具描述的前半部分；通用返回/取消/安全说明由基类追加。</summary>
    protected abstract string ShellDescription { get; }

    /// <summary>当前操作系统是否提供这个 Shell。</summary>
    protected abstract bool IsSupportedOnCurrentPlatform { get; }

    /// <summary>设置具体 Shell 的 FileName 与参数，命令文本保持原样。</summary>
    protected abstract void ConfigureStartInfo(ProcessStartInfo startInfo, string command);

    public IEnumerable<IToolV2> CreateCompanions(PersistentEnv env) => [new ShellWaitTool(), new ShellTerminateTool()];

    public Tool GetDefinition() => new()
    {
        name = ToolName,
        description =
            ShellDescription + " Returns the exit code, stdout, and stderr. Cancellation kills the whole " +
            "process tree. The command runs with full host privileges and is not sandboxed.",
        parameters =
        [
            (new ToolParameter
            {
                name = "command",
                type = ParameterType.String,
                description = "The command text to pass to the shell exactly as written."
            }, true),
            (new ToolParameter
            {
                name = "timeout_seconds",
                type = ParameterType.Number,
                description = "Required timeout in seconds (1-86400). On timeout the timeout_strategy decides " +
                              "whether to abort or to leave the process running for AI confirmation."
            }, true),
            (new ToolParameter
            {
                name = "timeout_strategy",
                type = ParameterType.String,
                description = "Optional timeout policy: 'abort' (default) kills the process tree and returns " +
                              "TOOL_TIMEOUT; 'wait_for_ai' keeps it running and returns a run_id for shell_wait " +
                              "or shell_terminate.",
                @enum = [TimeoutStrategyAbort, TimeoutStrategyWaitForAi]
            }, false),
            (new ToolParameter
            {
                name = "working_directory",
                type = ParameterType.String,
                description = "Optional working directory. Defaults to the host process's current directory."
            }, false)
        ]
    };

    public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!context.TryGetArguments<ShellInput>(out var args, out var argumentError) || args == null)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                argumentError ?? $"Invalid arguments for {ToolName}.");

        var command = args.command;
        if (string.IsNullOrWhiteSpace(command))
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'command' is required and must not be empty.");

        if (args.timeout_seconds is not int timeoutSeconds)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                "'timeout_seconds' is required for every shell command.");
        if (timeoutSeconds <= 0 || timeoutSeconds > 86_400)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                "'timeout_seconds' must be between 1 and 86400.");

        var strategy = string.IsNullOrWhiteSpace(args.timeout_strategy)
            ? TimeoutStrategyAbort
            : args.timeout_strategy;
        if (strategy is not (TimeoutStrategyAbort or TimeoutStrategyWaitForAi))
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                $"'timeout_strategy' must be '{TimeoutStrategyAbort}' or '{TimeoutStrategyWaitForAi}'.");

        string workingDirectory;
        try
        {
            workingDirectory = string.IsNullOrWhiteSpace(args.working_directory)
                ? Environment.CurrentDirectory
                : Path.GetFullPath(args.working_directory);
        }
        catch (Exception ex)
        {
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                $"Invalid working directory: '{args.working_directory}'.", ex.ToString());
        }

        if (!Directory.Exists(workingDirectory))
            return ToolResult.Fail(ToolErrorCodes.TargetNotFound,
                $"Working directory does not exist: {workingDirectory}");

        if (!IsSupportedOnCurrentPlatform)
            return ToolResult.Fail(ToolErrorCodes.ConfigInvalid,
                $"{ToolName} is not available on this platform ({ShellDisplayName} requires Windows).");

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        ConfigureStartInfo(psi, command);

        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return ToolResult.Fail(ToolErrorCodes.ServiceError,
                    $"Failed to start {ShellDisplayName}.");
            }
        }
        catch (Exception ex)
        {
            process.Dispose();
            return ToolResult.Fail(ToolErrorCodes.ServiceError,
                $"Failed to start {ShellDisplayName}: {ex.Message}", ex.ToString());
        }

        CancellationTokenRegistration killOnCancel = default;
        bool handedOffToBackground = false;
        try
        {
            try
            {
                // 命令没有 stdin 输入，直接关闭，避免等待输入的进程挂住。
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // 进程可能瞬间退出；输出/退出码仍然可以读取。
            }

            var stdout = new ShellOutputCapture(MaxOutputCharsPerStream);
            var stderr = new ShellOutputCapture(MaxOutputCharsPerStream);
            var stdoutTask = stdout.ReadLoopAsync(process.StandardOutput);
            var stderrTask = stderr.ReadLoopAsync(process.StandardError);

            // 取消回调先杀进程树，WaitForExitAsync(linked) 才会真正结束等待。
            killOnCancel = ct.Register(() => KillOrLog(process, "cancelled"));

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                KillOrLog(process, "cancelled");
                await WaitForExitAfterKillAsync(process, _debugOutput, ToolName);
                await DrainOutputAsync(stdoutTask, stderrTask, _debugOutput, ToolName);
                throw;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();

                if (strategy == TimeoutStrategyWaitForAi)
                {
                    var run = ShellRunRegistry.Register(
                        process, stdout, stderr, stdoutTask, stderrTask,
                        ToolName, ShellDisplayName, command, timeoutSeconds,
                        _debugOutput, killOnCancel);
                    handedOffToBackground = true;

                    return ToolResult.Fail(ToolErrorCodes.Timeout,
                        $"{ShellDisplayName} command timed out after {timeoutSeconds}s and is still running. " +
                        $"Run ID: {run.Id}. The process was left running for AI confirmation. " +
                        $"Call shell_wait with run_id '{run.Id}' and a timeout_seconds to continue waiting, " +
                        $"or call shell_terminate with that run_id to stop it.\n\n" +
                        BuildCapturedOutput(stdout.Snapshot(), stderr.Snapshot()));
                }

                KillOrLog(process, "timeout");
                await WaitForExitAfterKillAsync(process, _debugOutput, ToolName);
                await DrainOutputAsync(stdoutTask, stderrTask, _debugOutput, ToolName);
                return ToolResult.Fail(ToolErrorCodes.Timeout,
                    $"{ShellDisplayName} command exceeded timeout_seconds={timeoutSeconds} and was aborted; " +
                    $"the process tree was killed.\n\n" +
                    BuildCapturedOutput(stdout.Snapshot(), stderr.Snapshot()));
            }

            // 进程已经退出，但流里可能还有未读完的输出；如果此刻用户取消，仍按取消处理。
            ct.ThrowIfCancellationRequested();
            await DrainOutputAsync(stdoutTask, stderrTask, _debugOutput, ToolName);
            return ToolResult.Ok(ComposeContent(process.ExitCode, stdout.Snapshot(), stderr.Snapshot()));
        }
        finally
        {
            if (!handedOffToBackground)
            {
                killOnCancel.Dispose();
                process.Dispose();
            }
        }
    }

    internal static bool TryKillProcessTree(Process process, out Exception? error)
    {
        error = null;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            // 进程刚好自行退出：目标状态已经达成，不算失败。
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
        {
            error = ex;
            return false;
        }
    }

    private void KillOrLog(Process process, string reason)
    {
        if (TryKillProcessTree(process, out var error))
            return;

        // 取消/超时路径不能因为系统拒绝而卡住调用方；
        // 但要把“进程树可能没杀干净”留痕，而不是假装成功。
        _debugOutput?.Write(ToolName, "KillFailed",
            $"Failed to kill {ShellDisplayName} process tree ({reason}): {error}");
    }

    internal static async Task<bool> WaitForExitAfterKillAsync(
        Process process, IDebugOutputService? debugOutput, string toolName)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWaitLimit);
            return true;
        }
        catch (TimeoutException)
        {
            debugOutput?.Write(toolName, "KillWait",
                $"Killed shell process did not exit within {KillWaitLimit.TotalSeconds}s.");
            return false;
        }
        catch (InvalidOperationException)
        {
            // 进程已经没有关联的 OS 句柄（已退出），无需等待。
            return true;
        }
    }

    internal static async Task DrainOutputAsync(
        Task stdoutTask, Task stderrTask, IDebugOutputService? debugOutput = null, string toolName = "shell")
    {
        // 树已杀掉/已退出后流会关闭。这里最多再等一小段时间，确保不把半截输出当结果返回；
        // 无论如何取消异常必须上抛，不能因为管道没关而永远挂住。
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(KillWaitLimit);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            debugOutput?.Write(toolName, "OutputDrain",
                $"Shell process did not release output streams within {KillWaitLimit.TotalSeconds}s: {ex.Message}");
        }
    }

    internal static string ComposeContent(int exitCode, ShellOutputSnapshot stdout, ShellOutputSnapshot stderr)
        => "Exit code: " + exitCode + Environment.NewLine + Environment.NewLine +
           BuildCapturedOutput(stdout, stderr);

    internal static string BuildCapturedOutput(ShellOutputSnapshot stdout, ShellOutputSnapshot stderr)
    {
        var sb = new StringBuilder();
        if (stdout.Text.Length > 0)
        {
            sb.AppendLine("[stdout]");
            sb.Append(stdout.Text.TrimEnd('\r', '\n'));
        }

        if (stderr.Text.Length > 0)
        {
            if (sb.Length > 0)
                sb.AppendLine();
            sb.AppendLine("[stderr]");
            sb.Append(stderr.Text.TrimEnd('\r', '\n'));
        }

        if (sb.Length == 0)
            sb.Append("(no output captured)");

        if (stdout.Truncated)
            sb.AppendLine().Append(
                $"[stdout truncated: kept the first {MaxOutputCharsPerStream} chars of {stdout.TotalChars} total]");
        if (stderr.Truncated)
            sb.AppendLine().Append(
                $"[stderr truncated: kept the first {MaxOutputCharsPerStream} chars of {stderr.TotalChars} total]");

        return sb.ToString();
    }

    private sealed class ShellInput
    {
        public string? command { get; set; }
        public string? working_directory { get; set; }
        public int? timeout_seconds { get; set; }
        public string? timeout_strategy { get; set; }
    }
}
