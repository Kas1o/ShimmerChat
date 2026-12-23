using System.Diagnostics;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Shell;

/// <summary>Windows 命令提示符（cmd.exe）专用工具。</summary>
public sealed class RunCmdTool : ShellToolBase, IAutoCreateToolV2
{
    public static string NameKey => "tool.run_cmd";
    public static string DescriptionKey => "tool.run_cmd.desc";
    public static string[] CategoryKeys => ["category.shell"];

    public RunCmdTool() { }

    internal RunCmdTool(IDebugOutputService? debugOutput) : base(debugOutput) { }

    public static IAutoCreateToolV2 Create(PersistentEnv env) => new RunCmdTool(env.DebugOutput);

    protected override string ToolName => "run_cmd";
    protected override string ShellDisplayName => "cmd.exe";
    protected override string ShellDescription =>
        "Run a command with the Windows command prompt (cmd.exe).";
    protected override bool IsSupportedOnCurrentPlatform => OperatingSystem.IsWindows();

    protected override void ConfigureStartInfo(ProcessStartInfo startInfo, string command)
    {
        startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        // cmd.exe 的 /s 规则要求命令作为一整段外层加引号传入，不能交给 ArgumentList 按
        // 普通 argv 规则转义（cmd 不认反斜杠转义，会破坏命令里的双引号）。
        startInfo.Arguments = "/d /s /c \"" + command + "\"";
    }
}
