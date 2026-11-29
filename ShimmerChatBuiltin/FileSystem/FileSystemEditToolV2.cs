using System.Text;
using SharperLLM.FunctionCalling;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.FileSystem
{
    /// <summary>
    /// 按字符串替换编辑文本文件。实现 <see cref="IToolV3"/>：读写走异步 IO 并响应取消令牌；
    /// 参数非法、越权、目标文本不存在都返回结构化失败。
    /// </summary>
    public class FileSystemEditToolV2 : IAutoCreateToolV2, IToolV3
    {
        private readonly IKVDataService _kvData;

        public static string NameKey => "tool.edit_file";
        public static string DescriptionKey => "tool.edit_file.desc";
        public static string[] CategoryKeys => ["category.file_system", "category.read_write"];

        public FileSystemEditToolV2() { }

        private FileSystemEditToolV2(IKVDataService kvData)
        {
            _kvData = kvData;
        }

        public static IAutoCreateToolV2 Create(PersistentEnv env) =>
            new FileSystemEditToolV2(env.KVData);

        public Tool GetDefinition() => new()
        {
            name = "edit_file",
            description = "Edit a plain text file by replacing a specific string with a new string.",
            parameters =
            [
                (new ToolParameter { name = "path", type = ParameterType.String, description = "The file path to edit." }, true),
                (new ToolParameter { name = "old_string", type = ParameterType.String, description = "The exact text to find and replace." }, true),
                (new ToolParameter { name = "new_string", type = ParameterType.String, description = "The new text to replace with." }, true),
                (new ToolParameter { name = "replace_all", type = ParameterType.Boolean, description = "Replace all occurrences." }, false)
            ]
        };

        public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (!context.TryGetArguments<EditInput>(out var args, out var argumentError) || args == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, argumentError ?? "Invalid arguments.");

            var rawPath = args.path?.Trim();
            if (string.IsNullOrWhiteSpace(rawPath))
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'path' is required.");

            if (args.old_string == null)
                return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'old_string' is required.");

            if (args.new_string == null)
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    "'new_string' is required (pass an empty string to delete text).");

            if (args.old_string == args.new_string)
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    "'old_string' and 'new_string' are identical.");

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

            if (!File.Exists(path))
                return ToolResult.Fail(ToolErrorCodes.TargetNotFound, $"File not found: {path}");

            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(path, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ToolResult.Fail(
                    ToolErrorCodes.ServiceError,
                    $"Failed to read file: {path}",
                    ex.ToString());
            }

            var (_, _, isBinary) = FileSystemHelper.DetectEncodingAndRead(bytes);
            if (isBinary)
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"Target file appears to be binary: {path}");

            var encoding = DetectFileEncoding(bytes);
            var originalContent = encoding.GetString(bytes);

            if (!originalContent.Contains(args.old_string, StringComparison.Ordinal))
                return ToolResult.Fail(
                    ToolErrorCodes.InvalidArguments,
                    $"'old_string' was not found in {path}.");

            int occurrences;
            string newContent;
            if (args.replace_all)
            {
                occurrences = CountOccurrences(originalContent, args.old_string);
                newContent = originalContent.Replace(args.old_string, args.new_string, StringComparison.Ordinal);
            }
            else
            {
                occurrences = 1;
                int index = originalContent.IndexOf(args.old_string, StringComparison.Ordinal);
                newContent = originalContent[..index] + args.new_string + originalContent[(index + args.old_string.Length)..];
            }

            Encoding writeEnc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            if (encoding == Encoding.Unicode) writeEnc = Encoding.Unicode;
            else if (encoding == Encoding.BigEndianUnicode) writeEnc = Encoding.BigEndianUnicode;
            else if (encoding == Encoding.UTF32) writeEnc = Encoding.UTF32;

            try
            {
                await File.WriteAllTextAsync(path, newContent, writeEnc, ct);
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

            return ToolResult.Ok(
                $"File edited successfully.\nFile: {path}\n" +
                $"Replaced: {(args.replace_all ? $"{occurrences} occurrences" : "1 occurrence")}");
        }

        private static Encoding DetectFileEncoding(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8;
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode;
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode;
            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF) return Encoding.UTF32;
            return Encoding.UTF8;
        }

        private static int CountOccurrences(string text, string search)
        {
            int count = 0, i = 0;
            while ((i = text.IndexOf(search, i, StringComparison.Ordinal)) != -1) { count++; i += search.Length; }
            return count;
        }

        private sealed class EditInput
        {
            public string? path { get; set; }
            public string? old_string { get; set; }
            public string? new_string { get; set; }
            public bool replace_all { get; set; }
        }
    }
}
