using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.FileSystem
{
    /// <summary>
    /// 写入文本文件。实现 <see cref="IToolV3"/>：写入走异步 IO 并响应取消令牌；
    /// 参数非法、越权、编码不受支持都返回结构化失败，不做静默回退。
    /// </summary>
    public class FileSystemWriteToolV2 : IAutoCreateToolV2, IToolV3
    {
        private readonly IKVDataService _kvData;

        public static string NameKey => "tool.write_file";
        public static string DescriptionKey => "tool.write_file.desc";
        public static string[] CategoryKeys => ["category.file_system", "category.read_write"];

        public FileSystemWriteToolV2() { }

        private FileSystemWriteToolV2(IKVDataService kvData)
        {
            _kvData = kvData;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new FileSystemWriteToolV2(env.KVData);

        public Tool GetDefinition() => new()
        {
            name = "write_file",
            description = "Write plain text content to a file. Creates the file if it does not exist, overwrites if it does.",
            parameters =
            [
                (new ToolParameter { name = "path", type = ParameterType.String, description = "The file path to write to." }, true),
                (new ToolParameter { name = "content", type = ParameterType.String, description = "The text content to write." }, true),
                (new ToolParameter { name = "encoding", type = ParameterType.String, description = "Text encoding: utf-8, utf-8-bom, utf-16-le, utf-16-be. Default utf-8.", @enum = ["utf-8", "utf-8-bom", "utf-16-le", "utf-16-be"] }, false)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<WriteInput>(out var args, out var argumentError) || args == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            var rawPath = args.path?.Trim();
            if (string.IsNullOrWhiteSpace(rawPath))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'path' is required.");

            if (args.content == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'content' is required.");

            var (encoding, encodingError) = ResolveEncoding(args.encoding);
            if (encodingError != null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, encodingError);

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

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"Parent directory does not exist: {dir}");

            try
            {
                await File.WriteAllTextAsync(path, args.content, encoding, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.ServiceError,
                    $"Failed to write file: {path}",
                    ex.ToString());
            }

            var fi = new FileInfo(path);
            var encodingName = (args.encoding ?? "utf-8").Trim().ToLowerInvariant();

            return ToolResult.Ok(
                $"File written successfully.\nPath: {path}\nSize: {FileSystemHelper.FormatSize(fi.Length)}\n" +
                $"Encoding: {encodingName}\nLines: {args.content.Split('\n').Length}");
        }

        /// <summary>
        /// 编码名必须是声明过的四种之一（不区分大小写）。未知取值显式失败，
        /// 不做"悄悄按 utf-8 写"的回退——那会让模型以为自己的选择生效了。
        /// </summary>
        private static (Encoding Encoding, string? Error) ResolveEncoding(string? encoding)
        {
            var name = (encoding ?? "utf-8").Trim().ToLowerInvariant();

            return name switch
            {
                "utf-8" => (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), null),
                "utf-8-bom" => (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), null),
                "utf-16-le" => (Encoding.Unicode, null),
                "utf-16-be" => (Encoding.BigEndianUnicode, null),
                _ => (Encoding.UTF8,
                    $"Unsupported encoding '{encoding}'. Supported: utf-8, utf-8-bom, utf-16-le, utf-16-be.")
            };
        }

        private sealed class WriteInput
        {
            public string? path { get; set; }
            public string? content { get; set; }
            public string? encoding { get; set; }
        }
    }
}
