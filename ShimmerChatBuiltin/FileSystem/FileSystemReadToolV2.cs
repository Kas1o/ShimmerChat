using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.FileSystem
{
    /// <summary>
    /// 读取文本文件。实现 <see cref="IToolV3"/>：参数非法 / 越权 / 文件不存在返回结构化失败，
    /// 读取走异步 IO 并响应本轮取消令牌（用户取消时抛 <see cref="OperationCanceledException"/>，
    /// 由执行节点中止本轮，而不是伪造一个"读取失败"的文本结果）。
    /// </summary>
    public class FileSystemReadToolV2 : IAutoCreateToolV2, IToolV3
    {
        /// <summary>单次最多返回的字节数；超出时只读前这么多并注明截断。</summary>
        private const long MaxSize = 500 * 1024;

        private readonly IKVDataService _kvData;

        public static string NameKey => "tool.read_file";
        public static string DescriptionKey => "tool.read_file.desc";
        public static string[] CategoryKeys => ["category.file_system", "category.read_write"];

        public FileSystemReadToolV2() { }

        private FileSystemReadToolV2(IKVDataService kvData)
        {
            _kvData = kvData;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new FileSystemReadToolV2(env.KVData);

        public Tool GetDefinition() => new()
        {
            name = "read_file",
            description = "Read a file's content from the local file system. Automatically detects text encoding and returns a hint for binary files.",
            parameters =
            [
                (new ToolParameter
                {
                    name = "path",
                    type = ParameterType.String,
                    description = "The file path to read. Can be absolute or relative."
                }, true)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<ReadInput>(out var args, out var argumentError) || args == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            var rawPath = args.path?.Trim();
            if (string.IsNullOrWhiteSpace(rawPath))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'path' is required.");

            string path;
            try
            {
                path = Path.GetFullPath(rawPath);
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

            if (Directory.Exists(path))
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"Path is a directory, not a file: {path}");

            if (!File.Exists(path))
                return ToolResult.Fail(ToolErrorCodes.TargetNotFound, $"File not found: {path}");

            var fi = new FileInfo(path);

            byte[] bytes;
            try
            {
                if (fi.Length > MaxSize)
                {
                    await using var fs = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                    bytes = new byte[MaxSize];
                    await fs.ReadExactlyAsync(bytes, 0, (int)MaxSize, ct);
                }
                else
                {
                    bytes = await File.ReadAllBytesAsync(path, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户取消：交给执行节点按取消处理，不能伪装成工具失败。
                throw;
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.ServiceError,
                    $"Failed to read file: {path}",
                    ex.ToString());
            }

            var (content, encoding, isBinary) = FileSystemHelper.DetectEncodingAndRead(bytes);

            var sb = new StringBuilder();
            sb.AppendLine($"File: {path}");
            sb.AppendLine($"Size: {FileSystemHelper.FormatSize(fi.Length)}");

            if (isBinary)
            {
                sb.AppendLine("Type: Binary file detected.");
                sb.AppendLine($"Last Modified: {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
                return ToolResult.Ok(sb.ToString());
            }

            sb.AppendLine($"Encoding: {encoding}");
            sb.AppendLine($"Last Modified: {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}");

            if (fi.Length > MaxSize)
                sb.AppendLine($"Note: Showing first {MaxSize / 1024}KB only.");

            sb.AppendLine();
            sb.AppendLine("--- Content ---");
            sb.Append(content);

            return ToolResult.Ok(sb.ToString());
        }

        private sealed class ReadInput
        {
            public string? path { get; set; }
        }
    }
}
