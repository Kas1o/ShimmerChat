using System.Diagnostics;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Shell;

/// <summary>Windows PowerShell（powershell.exe，5.1）专用工具。</summary>
public sealed class RunWindowsPowerShellTool : ShellToolBase, IAutoCreateToolV2
{
    public static string NameKey => "tool.run_windows_powershell";
    public static string DescriptionKey => "tool.run_windows_powershell.desc";
    public static string[] CategoryKeys => ["category.shell"];

    public RunWindowsPowerShellTool() { }

    internal RunWindowsPowerShellTool(IDebugOutputService? debugOutput) : base(debugOutput) { }

    public static IAutoCreateToolV2 Create(PersistentEnv env) => new RunWindowsPowerShellTool(env.DebugOutput);

    protected override string ToolName => "run_windows_powershell";
    protected override string ShellDisplayName => "Windows PowerShell (powershell.exe)";
    protected override string ShellDescription =>
        "Run a command with Windows PowerShell 5.1 (powershell.exe).";
    protected override bool IsSupportedOnCurrentPlatform => OperatingSystem.IsWindows();

    internal static string ResolveExecutable()
    {
        var systemDirectory = Environment.SystemDirectory;
        if (!string.IsNullOrEmpty(systemDirectory))
        {
            var fullPath = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(fullPath))
                return fullPath;
        }

        return "powershell.exe";
    }

    protected override void ConfigureStartInfo(ProcessStartInfo startInfo, string command)
    {
        startInfo.FileName = ResolveExecutable();
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);
    }
}
