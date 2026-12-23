using System.Diagnostics;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Shell;

/// <summary>Bash 专用工具。</summary>
public sealed class RunBashTool : ShellToolBase, IAutoCreateToolV2
{
    public static string NameKey => "tool.run_bash";
    public static string DescriptionKey => "tool.run_bash.desc";
    public static string[] CategoryKeys => ["category.shell"];

    public RunBashTool() { }

    internal RunBashTool(IDebugOutputService? debugOutput) : base(debugOutput) { }

    public static IAutoCreateToolV2 Create(PersistentEnv env) => new RunBashTool(env.DebugOutput);

    protected override string ToolName => "run_bash";
    protected override string ShellDisplayName => "bash";
    protected override string ShellDescription => "Run a command with bash (-c).";
    protected override bool IsSupportedOnCurrentPlatform => true;

    protected override void ConfigureStartInfo(ProcessStartInfo startInfo, string command)
    {
        startInfo.FileName = "bash";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);
    }
}
