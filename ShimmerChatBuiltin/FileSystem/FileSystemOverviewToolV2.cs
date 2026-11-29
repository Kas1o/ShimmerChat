using System.Runtime.InteropServices;
using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.FileSystem
{
    /// <summary>
    /// 本地文件系统概览。无外部依赖，Create 直接 new。
    /// 实现 <see cref="IToolV3"/>：不产生业务失败，但枚举驱动器前响应取消令牌。
    /// </summary>
    public class FileSystemOverviewToolV2 : IAutoCreateToolV2, IToolV3
    {
        public static string NameKey => "tool.file_system_overview";
        public static string DescriptionKey => "tool.file_system_overview.desc";
        public static string[] CategoryKeys => ["category.file_system", "category.browse"];

        public static IAutoCreateToolV2 Create(PersistentEnv env) => new FileSystemOverviewToolV2();

        public Tool GetDefinition() => new()
        {
            name = "file_system_overview",
            description = "Get an overview of the local file system. On Windows shows all drives with capacity and free space.",
            parameters = null
        };

        public Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ToolResult.Ok(GetOverview(ct)));
        }

        private static string GetOverview(CancellationToken ct)
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== File System Overview ===");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
            sb.AppendLine($"Architecture: {RuntimeInformation.OSArchitecture}\n");

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var drives = DriveInfo.GetDrives();
                sb.AppendLine($"--- Drives ({drives.Length}) ---");
                foreach (var drive in drives)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var total = drive.TotalSize > 0 ? FileSystemHelper.FormatSize(drive.TotalSize) : "N/A";
                        var free = drive.TotalSize > 0 ? FileSystemHelper.FormatSize(drive.AvailableFreeSpace) : "N/A";
                        var pct = drive.TotalSize > 0
                            ? ((double)(drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize * 100).ToString("F1") + "%"
                            : "N/A";
                        sb.AppendLine($"  {drive.Name} [{drive.DriveType}] {drive.VolumeLabel}  Total: {total}  Free: {free}  Used: {pct}");
                    }
                    catch (Exception ex)
                    {
                        // 驱动器可能被拔出 / 无权限：该行降级为不可用，但原因必须可见。
                        sb.AppendLine($"  {drive.Name} [{drive.DriveType}] (unavailable: {ex.Message})");
                    }
                }
            }
            else
            {
                sb.AppendLine("--- Mount Points ---\n  Root: /");
                AppendFolder(sb, "Home", () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }

            sb.AppendLine("\n--- Special Folders ---");
            AppendFolder(sb, "Desktop", () => Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            AppendFolder(sb, "Documents", () => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AppendFolder(sb, "Downloads", FileSystemHelper.GetDownloadsPath);
            AppendFolder(sb, "Current", () => Environment.CurrentDirectory);

            return sb.ToString();
        }

        /// <summary>特殊目录在受限环境里可能不可读：输出 (unavailable: 原因) 而不是静默省略。</summary>
        private static void AppendFolder(StringBuilder sb, string label, Func<string> resolve)
        {
            try
            {
                sb.AppendLine($"  {label}:    {resolve()}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  {label}:    (unavailable: {ex.Message})");
            }
        }
    }
}
