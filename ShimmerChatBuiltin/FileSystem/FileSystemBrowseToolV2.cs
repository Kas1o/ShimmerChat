using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.FileSystem
{
    /// <summary>
    /// 浏览目录。实现 <see cref="IToolV3"/>：越权 / 目录不存在返回结构化失败；
    /// 逐项枚举期间响应取消令牌，长目录可以在用户停止时立刻中断。
    /// </summary>
    public class FileSystemBrowseToolV2 : IAutoCreateToolV2, IToolV3
    {
        /// <summary>子目录展开时每个目录最多列出的文件名数量。</summary>
        private const int MaxFilesPerSubdir = 50;

        private readonly IKVDataService _kvData;

        public static string NameKey => "tool.browse_directory";
        public static string DescriptionKey => "tool.browse_directory.desc";
        public static string[] CategoryKeys => ["category.file_system", "category.browse"];

        public FileSystemBrowseToolV2() { }

        private FileSystemBrowseToolV2(IKVDataService kvData)
        {
            _kvData = kvData;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new FileSystemBrowseToolV2(env.KVData);

        public Tool GetDefinition() => new()
        {
            name = "browse_directory",
            description = "List contents of a directory. Shows folders and files with their sizes.",
            parameters =
            [
                (new ToolParameter { name = "path", type = ParameterType.String, description = "The directory path to browse." }, true),
                (new ToolParameter { name = "include_subdirs", type = ParameterType.Boolean, description = "Whether to include first-level subdirectories." }, false)
            ]
        };

        public Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<BrowseInput>(out var args, out var argumentError) || args == null)
                return Task.FromResult(ToolResult.Fail(ToolErrorCodes.InvalidArguments,
                    argumentError ?? "Invalid arguments."));

            return Task.FromResult(Browse(args.path, args.include_subdirs, ct));
        }

        private ToolResult Browse(string? rawPath, bool includeSubdirs, CancellationToken ct)
        {
            var path = string.IsNullOrWhiteSpace(rawPath) ? "." : rawPath.Trim();

            try
            {
                path = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"Invalid path: '{rawPath}'.",
                    ex.ToString());
            }

            var config = FileSystemConfigManager.Load(_kvData);
            if (!FileSystemConfigManager.IsPathAllowed(path, config))
                return ToolResult.Fail(
                    ToolErrorCodes.AccessDenied,
                    $"Access denied: path '{path}' is not allowed.");

            if (!Directory.Exists(path))
                return ToolResult.Fail(ToolErrorCodes.TargetNotFound, $"Directory not found: {path}");

            string[] dirs, files;
            try
            {
                dirs = Directory.GetDirectories(path);
                files = Directory.GetFiles(path);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.ServiceError,
                    $"Failed to list directory: {path}",
                    ex.ToString());
            }

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Directory: {path}\n");

                sb.AppendLine($"--- Folders ({dirs.Length}) ---");
                foreach (var dir in dirs.OrderBy(d => d))
                {
                    ct.ThrowIfCancellationRequested();
                    sb.AppendLine($"  [DIR]  {Path.GetFileName(dir)}");
                }

                sb.AppendLine($"\n--- Files ({files.Length}) ---");
                foreach (var file in files.OrderBy(f => f))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(file);
                        sb.AppendLine($"  [FILE] {Path.GetFileName(file)}  ({FileSystemHelper.FormatSize(fi.Length)})");
                    }
                    catch (Exception ex)
                    {
                        // 单个文件读不到元数据不影响整份目录列表，但必须在输出里可见。
                        sb.AppendLine($"  [FILE] {Path.GetFileName(file)}  (size unavailable: {ex.Message})");
                    }
                }

                if (includeSubdirs && dirs.Length > 0)
                {
                    sb.AppendLine("\n--- Subdirectories ---");
                    foreach (var dir in dirs.OrderBy(d => d))
                    {
                        ct.ThrowIfCancellationRequested();
                        sb.AppendLine($"  [{Path.GetFileName(dir)}]");
                        try
                        {
                            var subFiles = Directory.GetFiles(dir);
                            foreach (var sf in subFiles.OrderBy(f => f).Take(MaxFilesPerSubdir))
                            {
                                ct.ThrowIfCancellationRequested();
                                sb.AppendLine($"    {Path.GetFileName(sf)}");
                            }

                            if (subFiles.Length > MaxFilesPerSubdir)
                                sb.AppendLine($"    ... and {subFiles.Length - MaxFilesPerSubdir} more files");
                        }
                        catch (Exception ex)
                        {
                            sb.AppendLine($"    [unavailable: {ex.Message}]");
                        }
                    }
                }

                return ToolResult.Ok(sb.ToString());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
        }

        private sealed class BrowseInput
        {
            public string? path { get; set; }
            public bool include_subdirs { get; set; }
        }
    }
}
