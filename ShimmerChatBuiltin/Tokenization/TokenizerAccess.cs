using System.Collections.Concurrent;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tokenization
{
    internal enum TokenizerLoadFailure
    {
        MissingConfig,
        FileNotFound,
        LoadFailed
    }

    internal sealed record TokenizerLoadResult(
        Tokenizers.HuggingFace.Tokenizer.Tokenizer? Tokenizer,
        string? ResolvedPath,
        TokenizerLoadFailure? Failure,
        string? Detail)
    {
        public bool Success => Tokenizer != null;
    }

    /// <summary>
    /// Tokenizer 配置读取、文件解析与实例缓存的单一入口。
    /// 配置位置固定为 KVData 的 <c>Tokenize/local_vocab_path</c>，与 Tokenizer 配置面板一致。
    /// </summary>
    internal static class TokenizerAccess
    {
        public const string KvCollection = "Tokenize";
        public const string KvKey = "local_vocab_path";

        /// <summary>按解析后的绝对路径缓存，跨节点与生成会话共享。</summary>
        private static readonly ConcurrentDictionary<string, Tokenizers.HuggingFace.Tokenizer.Tokenizer> Cache = new();

        public static TokenizerLoadResult Load(IKVDataService kvData)
        {
            var rawPath = kvData.Read(KvCollection, KvKey);
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return new TokenizerLoadResult(
                    null, null, TokenizerLoadFailure.MissingConfig,
                    "KVData Tokenize/local_vocab_path is empty.");
            }

            string resolvedPath;
            try
            {
                resolvedPath = Path.IsPathRooted(rawPath)
                    ? rawPath
                    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, rawPath));
            }
            catch (Exception ex)
            {
                return new TokenizerLoadResult(
                    null, rawPath, TokenizerLoadFailure.LoadFailed,
                    $"Could not resolve tokenizer path '{rawPath}': {ex.Message}");
            }

            if (!File.Exists(resolvedPath))
            {
                return new TokenizerLoadResult(
                    null, resolvedPath, TokenizerLoadFailure.FileNotFound,
                    $"Tokenizer file does not exist: {resolvedPath}");
            }

            try
            {
                var tokenizer = Cache.GetOrAdd(resolvedPath,
                    path => Tokenizers.HuggingFace.Tokenizer.Tokenizer.FromFile(path));
                return new TokenizerLoadResult(tokenizer, resolvedPath, null, null);
            }
            catch (Exception ex)
            {
                // 缓存工厂异常不会留下半成品；交给调用方转成显式失败结果。
                return new TokenizerLoadResult(
                    null, resolvedPath, TokenizerLoadFailure.LoadFailed, ex.Message);
            }
        }

        public static int CountTokens(
            Tokenizers.HuggingFace.Tokenizer.Tokenizer tokenizer, string? text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;

            return tokenizer.Encode(text, addSpecialTokens: true)
                .FirstOrDefault()?.Ids?.Count ?? 0;
        }
    }
}
