using System.Diagnostics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using SharperLLM.FunctionCalling;
using ShimmerChatBuiltin.Shell;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Shell;

/// <summary>
/// cmd / Windows PowerShell / PowerShell 7+ / bash 是四个独立工具：固定各自的 Shell，
/// 不靠 shell 参数切换；timeout_seconds 必须由模型提供，timeout_strategy 默认 abort，
/// 也可选 wait_for_ai：保留进程、返回 run_id，由 shell_wait / shell_terminate 确认下一步。
/// </summary>
public class ShellToolsTests
{
    private static ToolInvocationContext Context(string argsJson) => new()
    {
        ToolCallId = "shell-1",
        ToolName = "shell-tool",
        ArgumentsJson = argsJson,
        RoundIndex = 0
    };

    private static string Args(object value) => JsonConvert.SerializeObject(value);

    private static void AssertNoFixedShellIsPrescribed(string name, Tool tool)
    {
        tool.parameters.Should().NotBeNull(name);
        tool.parameters!.Select(p => p.parameter.name).Should().NotContain("shell");
        var timeout = tool.parameters.Single(p => p.parameter.name == "timeout_seconds");
        timeout.required.Should().BeTrue($"{name} 必须要求模型给出 timeout_seconds");
        var strategy = tool.parameters.Single(p => p.parameter.name == "timeout_strategy");
        strategy.required.Should().BeFalse();
        strategy.parameter.@enum.Should().Contain(["abort", "wait_for_ai"]);
    }

    private static IEnumerable<ShellToolBase> AvailableTools()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return new RunCmdTool();
            yield return new RunWindowsPowerShellTool();
        }

        if (ExecutableRuns("pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "exit 0"))
            yield return new RunPowerShellTool();
        if (ExecutableRuns("bash", "-c", "exit 0"))
            yield return new RunBashTool();
    }

    private static bool ExecutableRuns(string fileName, params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi);
            if (process == null)
                return false;
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public void Definitions_AreFourDistinctFixedShellTools()
    {
        var tools = new ShellToolBase[]
        {
            new RunCmdTool(),
            new RunWindowsPowerShellTool(),
            new RunPowerShellTool(),
            new RunBashTool()
        };
        var definitions = tools.Select(tool => tool.GetDefinition()).ToList();

        definitions.Select(d => d.name).Should().Equal(
            "run_cmd", "run_windows_powershell", "run_powershell", "run_bash");
        definitions.Select(d => d.name).Should().OnlyHaveUniqueItems();
        foreach (var definition in definitions)
            AssertNoFixedShellIsPrescribed(definition.name, definition);

        var companionDefinitions = new IToolV2[] { new ShellWaitTool(), new ShellTerminateTool() }
            .Select(tool => tool.GetDefinition())
            .ToList();
        companionDefinitions.Select(d => d.name).Should().Equal("shell_wait", "shell_terminate");
        companionDefinitions.Should().OnlyContain(d =>
            d.parameters != null
            && d.parameters.Any(p => p.parameter.name == "run_id" && p.required));
        companionDefinitions[0].parameters!.Single(p => p.parameter.name == "timeout_seconds")
            .required.Should().BeTrue();
    }

    [Fact]
    public async Task EachAvailableShell_ExecutesEcho()
    {
        var tools = AvailableTools().ToList();
        tools.Should().NotBeEmpty();

        foreach (var tool in tools)
        {
            var name = tool.GetDefinition().name;
            var result = await tool.ExecuteAsync(
                Context(Args(new { command = $"echo hello-{name}", timeout_seconds = 30 })),
                CancellationToken.None);

            result.Status.Should().Be(ToolResultStatus.Completed, name);
            result.Content.Should().Contain("Exit code: 0", name);
            result.Content.Should().Contain($"hello-{name}", name);
        }
    }

    [Fact]
    public async Task EachAvailableShell_ReportsNonZeroExitAsCommandResult()
    {
        foreach (var tool in AvailableTools())
        {
            var name = tool.GetDefinition().name;
            var command = tool is RunCmdTool ? "exit /b 7" : "exit 7";
            var result = await tool.ExecuteAsync(
                Context(Args(new { command, timeout_seconds = 30 })), CancellationToken.None);

            result.Status.Should().Be(ToolResultStatus.Completed, name);
            result.Content.Should().Contain("Exit code: 7", name);
        }
    }

    [Fact]
    public async Task InvalidArguments_AreExplicitFailures()
    {
        var tool = OperatingSystem.IsWindows() ? (ShellToolBase)new RunCmdTool() : new RunBashTool();

        var missing = await tool.ExecuteAsync(Context("{}"), CancellationToken.None);
        missing.Status.Should().Be(ToolResultStatus.Failed);
        missing.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);

        var missingTimeout = await tool.ExecuteAsync(
            Context(Args(new { command = "echo x" })), CancellationToken.None);
        missingTimeout.Status.Should().Be(ToolResultStatus.Failed);
        missingTimeout.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
        missingTimeout.ErrorMessage.Should().Contain("timeout_seconds");

        var zeroTimeout = await tool.ExecuteAsync(
            Context(Args(new { command = "echo x", timeout_seconds = 0 })), CancellationToken.None);
        zeroTimeout.Status.Should().Be(ToolResultStatus.Failed);
        zeroTimeout.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);

        var badStrategy = await tool.ExecuteAsync(
            Context(Args(new { command = "echo x", timeout_seconds = 5, timeout_strategy = "ignore" })),
            CancellationToken.None);
        badStrategy.Status.Should().Be(ToolResultStatus.Failed);
        badStrategy.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);

        var missingDirectory = await tool.ExecuteAsync(
            Context(Args(new
            {
                command = "echo x",
                timeout_seconds = 5,
                working_directory = Path.Combine(Path.GetTempPath(),
                    "shimmer-missing-" + Guid.NewGuid().ToString("N"))
            })),
            CancellationToken.None);
        missingDirectory.Status.Should().Be(ToolResultStatus.Failed);
        missingDirectory.ErrorCode.Should().Be(ToolErrorCodes.TargetNotFound);
    }

    [Fact]
    public async Task PwshSpecificTool_UsesPwsh_WhenInstalled()
    {
        if (!ExecutableRuns("pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "exit 0"))
            return;

        var result = await new RunPowerShellTool().ExecuteAsync(
            Context(Args(new { command = "Write-Output 'hello-pwsh'", timeout_seconds = 30 })),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("hello-pwsh");
    }

    [Fact]
    public async Task WindowsPowerShellSpecificTool_ExecutesQuotedCommand()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var result = await new RunWindowsPowerShellTool().ExecuteAsync(
            Context(Args(new { command = "Write-Output 'hello windows powershell'", timeout_seconds = 30 })),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("hello windows powershell");
    }

    [Fact]
    public async Task Timeout_DefaultAbort_IsToolFailureAndPrompt()
    {
        var tool = OperatingSystem.IsWindows() ? (ShellToolBase)new RunCmdTool() : new RunBashTool();
        var command = tool is RunCmdTool ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";

        var started = Stopwatch.StartNew();
        var result = await tool.ExecuteAsync(
            Context(Args(new { command, timeout_seconds = 1 })), CancellationToken.None);
        started.Stop();

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.Timeout);
        result.ErrorMessage.Should().Contain("aborted");
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Cancellation_KillsTheWholeProcessTreeAndPropagates()
    {
        var pidFile = Path.Combine(Path.GetTempPath(),
            "shimmer-shell-child-" + Guid.NewGuid().ToString("N") + ".pid");
        var tool = OperatingSystem.IsWindows() ? (ShellToolBase)new RunCmdTool() : new RunBashTool();
        var command = tool is RunCmdTool
            ? BuildWindowsChildCommand(pidFile)
            : $"sleep 30 & echo $! > '{pidFile}'";
        using var cts = new CancellationTokenSource();

        var running = tool.ExecuteAsync(
            Context(Args(new { command, timeout_seconds = 30 })), cts.Token);

        var childPid = await WaitForPidAsync(pidFile, TimeSpan.FromSeconds(10));
        cts.Cancel();

        var started = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        started.Stop();

        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
        await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WaitForAiTimeout_KeepsProcessAlive_ThenWaitAndTerminateConfirmIt()
    {
        var tool = OperatingSystem.IsWindows() ? (ShellToolBase)new RunCmdTool() : new RunBashTool();
        var command = tool is RunCmdTool ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";

        var timedOut = await tool.ExecuteAsync(
            Context(Args(new { command, timeout_seconds = 1, timeout_strategy = "wait_for_ai" })),
            CancellationToken.None);

        timedOut.Status.Should().Be(ToolResultStatus.Failed);
        timedOut.ErrorCode.Should().Be(ToolErrorCodes.Timeout);
        timedOut.ErrorMessage.Should().Contain("still running");
        var runId = ExtractRunId(timedOut.ErrorMessage!);

        var stillRunning = await new ShellWaitTool().ExecuteAsync(
            Context(Args(new { run_id = runId, timeout_seconds = 1 })), CancellationToken.None);
        stillRunning.Status.Should().Be(ToolResultStatus.Failed);
        stillRunning.ErrorCode.Should().Be(ToolErrorCodes.Timeout);
        stillRunning.ErrorMessage.Should().Contain(runId);

        var terminated = await new ShellTerminateTool().ExecuteAsync(
            Context(Args(new { run_id = runId })), CancellationToken.None);
        terminated.Status.Should().Be(ToolResultStatus.Completed);
        terminated.Content.Should().Contain(runId);
        terminated.Content.Should().Contain("Exit code:");

        var gone = await new ShellWaitTool().ExecuteAsync(
            Context(Args(new { run_id = runId, timeout_seconds = 1 })), CancellationToken.None);
        gone.Status.Should().Be(ToolResultStatus.Failed);
        gone.ErrorCode.Should().Be(ToolErrorCodes.TargetNotFound);
    }

    [Fact]
    public async Task WaitForAiTimeout_ProcessMayFinishBeforeConfirmation()
    {
        var tool = OperatingSystem.IsWindows() ? (ShellToolBase)new RunCmdTool() : new RunBashTool();
        var command = tool is RunCmdTool
            ? "ping -n 3 127.0.0.1 > nul & echo done-after-timeout"
            : "sleep 2; echo done-after-timeout";

        var timedOut = await tool.ExecuteAsync(
            Context(Args(new { command, timeout_seconds = 1, timeout_strategy = "wait_for_ai" })),
            CancellationToken.None);
        timedOut.ErrorCode.Should().Be(ToolErrorCodes.Timeout);
        var runId = ExtractRunId(timedOut.ErrorMessage!);

        var completed = await new ShellWaitTool().ExecuteAsync(
            Context(Args(new { run_id = runId, timeout_seconds = 15 })), CancellationToken.None);

        completed.Status.Should().Be(ToolResultStatus.Completed);
        completed.Content.Should().Contain("Exit code: 0");
        completed.Content.Should().Contain("done-after-timeout");

        var gone = await new ShellTerminateTool().ExecuteAsync(
            Context(Args(new { run_id = runId })), CancellationToken.None);
        gone.ErrorCode.Should().Be(ToolErrorCodes.TargetNotFound);
    }

    [Fact]
    public void ShellTools_AddCompanionsAndDeduplicateThem()
    {
        var env = new PersistentEnv
        {
            KVData = Mock.Of<IKVDataService>(),
            ToolRegistry = Mock.Of<IToolRegistry>(),
            Serializer = Mock.Of<IPreGenerationNodeSerializer>(),
            LocService = Mock.Of<ILocService>(),
            DebugOutput = Mock.Of<IDebugOutputService>(),
            Chat = new Chat { Name = "companions" },
            Agent = Agent.Create("agent", "")
        };

        var tools = new List<IToolV2>();
        tools.AddWithCompanions(new RunCmdTool(), env);
        tools.AddWithCompanions(new RunBashTool(), env);

        tools.Select(t => t.GetDefinition().name).Should().Contain([
            "run_cmd", "run_bash", "shell_wait", "shell_terminate"
        ]);
        tools.Select(t => t.GetDefinition().name).Should().OnlyHaveUniqueItems();
    }

    private static string ExtractRunId(string message)
    {
        var match = Regex.Match(message, @"Run ID:\s*(sh-[0-9a-f]+)");
        match.Success.Should().BeTrue("超时消息必须带可确认的 run_id");
        return match.Groups[1].Value;
    }

    private static string BuildWindowsChildCommand(string pidFile)
    {
        var script =
            "$child = Start-Process -FilePath 'cmd.exe' " +
            "-ArgumentList '/c','ping -n 60 127.0.0.1 > nul' " +
            "-PassThru -WindowStyle Hidden; " +
            $"$child.Id | Set-Content -LiteralPath '{pidFile}'; " +
            "Wait-Process -Id $child.Id";
        return $"powershell -NoProfile -ExecutionPolicy Bypass -Command \"{script}\"";
    }

    private static async Task<int> WaitForPidAsync(string path, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (File.Exists(path))
            {
                var text = await File.ReadAllTextAsync(path);
                if (int.TryParse(text.Trim(), out var pid))
                    return pid;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Child pid file '{path}' was not written in {timeout}.");
    }

    private static async Task WaitForProcessExitAsync(int processId, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Child process {processId} was not killed within {timeout}.");
    }
}
