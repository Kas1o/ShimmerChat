using System.Diagnostics;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Shell;

/// <summary>PowerShell 7+（pwsh）专用工具。</summary>
public sealed class RunPowerShellTool : ShellToolBase, IAutoCreateToolV2
{
    public static string NameKey => "tool.run_powershell";
    public static string DescriptionKey => "tool.run_powershell.desc";
    public static string[] CategoryKeys => ["category.shell"];

    public RunPowerShellTool() { }

    internal RunPowerShellTool(IDebugOutputService? debugOutput) : base(debugOutput) { }

    public static IAutoCreateToolV2 Create(PersistentEnv env) => new RunPowerShellTool(env.DebugOutput);

    protected override string ToolName => "run_powershell";
    protected override string ShellDisplayName => "PowerShell (pwsh)";
    protected override string ShellDescription =>
        "Run a command with PowerShell 7+ (pwsh).";
    protected override bool IsSupportedOnCurrentPlatform => true;

    protected override void ConfigureStartInfo(ProcessStartInfo startInfo, string command)
    {
        startInfo.FileName = "pwsh";
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);
    }
}
