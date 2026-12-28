using System.Collections.Concurrent;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tokenization
{
    internal enum TokenizerLoadFailure
    {
        /// <summary>没有任何 Tokenizer 配置，或选中的配置尚未填写模型路径。</summary>
        MissingConfig,
        /// <summary>配置存储损坏或内容非法。</summary>
        ConfigInvalid,
        /// <summary>节点显式指定的配置 ID 不存在。</summary>
        ProfileNotFound,
        /// <summary>没有设置当前使用的配置。</summary>
        ActiveNotSelected,
        /// <summary>当前使用的配置 ID 已不存在。</summary>
        ActiveProfileNotFound,
        FileNotFound,
        LoadFailed
    }

    internal sealed record TokenizerLoadResult(
        Tokenizers.HuggingFace.Tokenizer.Tokenizer? Tokenizer,
        string? ResolvedPath,
        string? ProfileId,
        string? ProfileName,
        TokenizerLoadFailure? Failure,
        string? Detail)
    {
        public bool Success => Tokenizer != null;
    }

    /// <summary>
    /// Tokenizer 配置读取、文件解析与实例缓存的单一入口。
    /// 配置来自 <see cref="TokenizerProfileStore"/>（与 Tokenizer 配置面板一致）；
    /// profileId 留空时使用当前激活配置，显式指定时只使用该配置，不存在则显式失败。
    /// </summary>
    internal static class TokenizerAccess
    {
        /// <summary>按解析后的绝对路径缓存，跨节点与生成会话共享。</summary>
        private static readonly ConcurrentDictionary<string, Tokenizers.HuggingFace.Tokenizer.Tokenizer> Cache = new();

        public static TokenizerLoadResult Load(IKVDataService kvData, string? profileId = null)
        {
            ArgumentNullException.ThrowIfNull(kvData);

            var profiles = TokenizerProfileStore.EnsureMigrated(kvData, out var storeError);
            if (storeError is not null)
            {
                return new TokenizerLoadResult(
                    null, null, null, null, TokenizerLoadFailure.ConfigInvalid, storeError);
            }

            if (profiles.Count == 0)
            {
                return new TokenizerLoadResult(
                    null, null, null, null, TokenizerLoadFailure.MissingConfig,
                    $"No tokenizer profile configured (KVData {TokenizerProfileStore.Space}/{TokenizerProfileStore.ProfilesKey} is empty).");
            }

            TokenizerProfile? profile;
            if (!string.IsNullOrWhiteSpace(profileId))
            {
                var requestedId = profileId.Trim();
                profile = profiles.FirstOrDefault(p => string.Equals(p.Id, requestedId, StringComparison.Ordinal));
                if (profile is null)
                {
                    return new TokenizerLoadResult(
                        null, null, requestedId, null, TokenizerLoadFailure.ProfileNotFound,
                        $"Tokenizer profile '{requestedId}' does not exist.");
                }
            }
            else
            {
                var activeId = TokenizerProfileStore.GetActiveId(kvData);
                if (string.IsNullOrWhiteSpace(activeId))
                {
                    return new TokenizerLoadResult(
                        null, null, null, null, TokenizerLoadFailure.ActiveNotSelected,
                        "No active tokenizer profile is selected.");
                }

                profile = profiles.FirstOrDefault(p => string.Equals(p.Id, activeId, StringComparison.Ordinal));
                if (profile is null)
                {
                    return new TokenizerLoadResult(
                        null, null, activeId, null, TokenizerLoadFailure.ActiveProfileNotFound,
                        $"Active tokenizer profile '{activeId}' does not exist.");
                }
            }

            if (string.IsNullOrWhiteSpace(profile.ModelPath))
            {
                return new TokenizerLoadResult(
                    null, null, profile.Id, profile.Name, TokenizerLoadFailure.MissingConfig,
                    $"Tokenizer profile '{profile.Id}' has no model path configured.");
            }

            if (!TryResolvePath(profile.ModelPath, out var resolvedPath, out var resolveError))
            {
                return new TokenizerLoadResult(
                    null, null, profile.Id, profile.Name, TokenizerLoadFailure.LoadFailed, resolveError);
            }

            if (!File.Exists(resolvedPath))
            {
                return new TokenizerLoadResult(
                    null, resolvedPath, profile.Id, profile.Name, TokenizerLoadFailure.FileNotFound,
                    $"Tokenizer file does not exist: {resolvedPath}");
            }

            try
            {
                var tokenizer = Cache.GetOrAdd(resolvedPath,
                    path => Tokenizers.HuggingFace.Tokenizer.Tokenizer.FromFile(path));
                return new TokenizerLoadResult(tokenizer, resolvedPath, profile.Id, profile.Name, null, null);
            }
            catch (Exception ex)
            {
                // 缓存工厂异常不会留下半成品；交给调用方转成显式失败结果。
                return new TokenizerLoadResult(
                    null, resolvedPath, profile.Id, profile.Name, TokenizerLoadFailure.LoadFailed, ex.Message);
            }
        }

        /// <summary>
        /// 把相对路径按程序目录解析为绝对路径；空路径或非法路径返回明确原因。
        /// 面板的加载测试与节点执行共用这一份解析规则。
        /// </summary>
        public static bool TryResolvePath(string? rawPath, out string resolvedPath, out string error)
        {
            resolvedPath = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                error = "Tokenizer model path is empty.";
                return false;
            }

            try
            {
                resolvedPath = Path.IsPathRooted(rawPath)
                    ? rawPath
                    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, rawPath));
                return true;
            }
            catch (Exception ex)
            {
                error = $"Could not resolve tokenizer path '{rawPath}': {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 节点共用的失败映射：错误码与本地化消息只在这里定义，避免各节点各写一份。
        /// </summary>
        public static (string Code, string Message) DescribeFailure(TokenizerLoadResult load, ILocService loc)
        {
            return load.Failure switch
            {
                TokenizerLoadFailure.MissingConfig => (
                    NodeErrorCodes.ConfigNotFound,
                    string.IsNullOrEmpty(load.ProfileId)
                        ? loc["node_err.tokenizer_not_configured"]
                        : loc.Format("node_err.tokenizer_path_empty",
                            string.IsNullOrWhiteSpace(load.ProfileName) ? load.ProfileId : load.ProfileName)),
                TokenizerLoadFailure.ConfigInvalid => (
                    NodeErrorCodes.DataMissing,
                    loc.Format("node_err.tokenizer_config_invalid", load.Detail ?? string.Empty)),
                TokenizerLoadFailure.ProfileNotFound => (
                    NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.tokenizer_profile_not_found", load.ProfileId ?? string.Empty)),
                TokenizerLoadFailure.ActiveNotSelected => (
                    NodeErrorCodes.ConfigNotFound,
                    loc["node_err.tokenizer_active_not_set"]),
                TokenizerLoadFailure.ActiveProfileNotFound => (
                    NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.tokenizer_active_missing", load.ProfileId ?? string.Empty)),
                TokenizerLoadFailure.FileNotFound => (
                    NodeErrorCodes.ConfigNotFound,
                    loc.Format("node_err.tokenizer_file_missing", load.ResolvedPath ?? string.Empty)),
                TokenizerLoadFailure.LoadFailed => (
                    NodeErrorCodes.ServiceError,
                    loc.Format("node_err.tokenizer_load_failed", load.Detail ?? string.Empty)),
                _ => (
                    NodeErrorCodes.ServiceError,
                    loc.Format("node_err.tokenizer_load_failed", load.Detail ?? string.Empty))
            };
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
