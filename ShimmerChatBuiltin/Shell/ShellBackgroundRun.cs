using System.Collections.Concurrent;
using System.Diagnostics;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Shell;

internal sealed record ShellBackgroundWaitResult(
    bool Completed,
    int ExitCode,
    ShellOutputSnapshot Stdout,
    ShellOutputSnapshot Stderr);

internal sealed record ShellBackgroundTerminateResult(
    bool Succeeded,
    bool AlreadyExited,
    int ExitCode,
    ShellOutputSnapshot Stdout,
    ShellOutputSnapshot Stderr,
    string? Error);

/// <summary>
/// 超时策略为 wait_for_ai 时被保留在后台的 Shell 进程。进程继续运行，输出继续被捕获；
/// AI 通过 run_id 调用 shell_wait / shell_terminate 确认下一步。
/// </summary>
internal sealed class ShellBackgroundRun : IDisposable
{
    private readonly Process _process;
    private readonly ShellOutputCapture _stdout;
    private readonly ShellOutputCapture _stderr;
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly Task _exitTask;
    private readonly IDebugOutputService? _debugOutput;
    private readonly CancellationTokenRegistration _killOnGenerationCancel;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _disposed;

    internal ShellBackgroundRun(
        string id,
        Process process,
        ShellOutputCapture stdout,
        ShellOutputCapture stderr,
        Task stdoutTask,
        Task stderrTask,
        string toolName,
        string shellDisplayName,
        string command,
        int timeoutSeconds,
        IDebugOutputService? debugOutput,
        CancellationTokenRegistration killOnGenerationCancel)
    {
        Id = id;
        _process = process;
        _stdout = stdout;
        _stderr = stderr;
        _stdoutTask = stdoutTask;
        _stderrTask = stderrTask;
        ToolName = toolName;
        ShellDisplayName = shellDisplayName;
        Command = command;
        TimeoutSeconds = timeoutSeconds;
        _debugOutput = debugOutput;
        _killOnGenerationCancel = killOnGenerationCancel;
        CreatedAt = DateTime.UtcNow;
        _exitTask = process.WaitForExitAsync();
    }

    public string Id { get; }
    public string ToolName { get; }
    public string ShellDisplayName { get; }
    public string Command { get; }
    public int TimeoutSeconds { get; }
    public DateTime CreatedAt { get; }

    internal CancellationToken LifetimeToken => _lifetimeCts.Token;

    public bool HasExited => _exitTask.IsCompleted;

    public async Task<ShellBackgroundWaitResult> WaitAsync(int timeoutSeconds, CancellationToken ct)
    {
        if (!_exitTask.IsCompleted)
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), delayCts.Token);
            var winner = await Task.WhenAny(_exitTask, delayTask);

            if (winner == _exitTask || _exitTask.IsCompleted)
            {
                delayCts.Cancel();
                await _exitTask;
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                return new ShellBackgroundWaitResult(
                    false, 0, _stdout.Snapshot(), _stderr.Snapshot());
            }
        }

        await _exitTask;
        await ShellToolBase.DrainOutputAsync(_stdoutTask, _stderrTask, _debugOutput, ToolName);
        return new ShellBackgroundWaitResult(
            true, _process.ExitCode, _stdout.Snapshot(), _stderr.Snapshot());
    }

    public async Task<ShellBackgroundTerminateResult> TerminateAsync()
    {
        bool alreadyExited = _exitTask.IsCompleted;
        if (!alreadyExited)
        {
            if (!ShellToolBase.TryKillProcessTree(_process, out var error))
            {
                return new ShellBackgroundTerminateResult(
                    false, false, 0, _stdout.Snapshot(), _stderr.Snapshot(), error?.ToString());
            }

            if (!await ShellToolBase.WaitForExitAfterKillAsync(_process, _debugOutput, "shell_terminate"))
            {
                return new ShellBackgroundTerminateResult(
                    false, false, 0, _stdout.Snapshot(), _stderr.Snapshot(),
                    "The process tree did not exit after termination was requested.");
            }
        }

        await _exitTask;
        await ShellToolBase.DrainOutputAsync(_stdoutTask, _stderrTask, _debugOutput, ToolName);
        return new ShellBackgroundTerminateResult(
            true, alreadyExited, _process.ExitCode,
            _stdout.Snapshot(), _stderr.Snapshot(), null);
    }

    /// <summary>后台运行超过存活上限：杀进程树但保留记录，之后仍可通过 shell_wait 取回最终输出。</summary>
    internal async Task KillForExpiryAsync()
    {
        if (_exitTask.IsCompleted)
            return;

        if (!ShellToolBase.TryKillProcessTree(_process, out var error))
        {
            _debugOutput?.Write(ToolName, "KillFailed",
                $"Failed to kill expired background shell run {Id}: {error}");
            return;
        }

        await ShellToolBase.WaitForExitAfterKillAsync(_process, _debugOutput, ToolName);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        _killOnGenerationCancel.Dispose();

        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                       or NotSupportedException)
        {
            _debugOutput?.Write(ToolName, "KillFailed",
                $"Failed to dispose background shell run {Id}: {ex}");
        }

        _process.Dispose();
    }
}

/// <summary>
/// 超时后留给 AI 确认的 Shell 运行登记表。状态只存在于当前进程：重启会清除登记并结束已启动的进程。
/// </summary>
internal static class ShellRunRegistry
{
    private static readonly ConcurrentDictionary<string, ShellBackgroundRun> Runs = new();
    private static readonly TimeSpan MaxBackgroundLifetime = TimeSpan.FromMinutes(30);

    public static ShellBackgroundRun Register(
        Process process,
        ShellOutputCapture stdout,
        ShellOutputCapture stderr,
        Task stdoutTask,
        Task stderrTask,
        string toolName,
        string shellDisplayName,
        string command,
        int timeoutSeconds,
        IDebugOutputService? debugOutput,
        CancellationTokenRegistration killOnGenerationCancel)
    {
        string id;
        do
        {
            id = "sh-" + Guid.NewGuid().ToString("N")[..12];
        } while (Runs.ContainsKey(id));

        var run = new ShellBackgroundRun(
            id, process, stdout, stderr, stdoutTask, stderrTask,
            toolName, shellDisplayName, command, timeoutSeconds, debugOutput, killOnGenerationCancel);
        Runs[id] = run;
        _ = ExpireAsync(run);
        return run;
    }

    public static bool TryGet(string? runId, out ShellBackgroundRun? run)
    {
        run = null;
        if (string.IsNullOrWhiteSpace(runId))
            return false;

        return Runs.TryGetValue(runId.Trim(), out run);
    }

    public static void Remove(ShellBackgroundRun run)
        => Runs.TryRemove(run.Id, out _);

    private static async Task ExpireAsync(ShellBackgroundRun run)
    {
        try
        {
            await Task.Delay(MaxBackgroundLifetime, run.LifetimeToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // 超时未确认的后台进程不能无限存活。这里只杀进程树、保留登记，
        // 这样 AI 之后仍能通过 shell_wait 读取最终输出与退出码。
        await run.KillForExpiryAsync();
    }
}
