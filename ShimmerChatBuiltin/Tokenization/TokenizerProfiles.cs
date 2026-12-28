using System.Text.Json;
using ShimmerChatBuiltin.Options;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tokenization
{
    /// <summary>一份可切换的本地 Tokenizer 配置。</summary>
    public sealed class TokenizerProfile
    {
        /// <summary>稳定持久化标识；节点通过它固定引用某份配置。</summary>
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        /// <summary>HuggingFace tokenizer.json 的路径；相对路径相对于程序目录解析。</summary>
        public string ModelPath { get; set; } = string.Empty;

        /// <summary>收藏标记；只影响配置选择器与检索列表的排序，不改变持久化顺序。</summary>
        public bool Pinned { get; set; }

        /// <summary>复制一份配置；Id 由调用方重新分配，避免与源配置冲突。</summary>
        public TokenizerProfile Clone() => new()
        {
            Id = string.Empty,
            Name = Name,
            ModelPath = ModelPath,
            Pinned = Pinned
        };
    }

    /// <summary>
    /// Tokenizer 配置的多配置存储。数据落在 KV 的 Tokenize 空间：
    /// <c>profiles</c> = JSON 数组，<c>active</c> = 当前配置 id。
    /// 旧版的单个 <c>local_vocab_path</c> 会在首次读取时迁移为 id 为 <c>default</c> 的配置；
    /// 写入过 <c>profiles</c>（即使保存为空列表）后不再触发迁移，避免删除全部配置后旧数据复活。
    /// </summary>
    public static class TokenizerProfileStore
    {
        public const string Space = "Tokenize";
        public const string ProfilesKey = "profiles";
        public const string ActiveKey = "active";
        public const string LegacyPathKey = "local_vocab_path";
        public const string DefaultProfileId = "default";

        public static List<TokenizerProfile> Load(IKVDataService kv) => Load(kv, out _);

        /// <summary>
        /// 读取配置列表；JSON 损坏或内容非法时通过 error 返回明确原因，不再伪装成「没有配置」。
        /// </summary>
        public static List<TokenizerProfile> Load(IKVDataService kv, out string? error)
        {
            ArgumentNullException.ThrowIfNull(kv);
            error = null;

            var raw = kv.Read(Space, ProfilesKey);
            if (raw is null)
                return [];

            return Parse(raw, out error);
        }

        public static void Save(IKVDataService kv, IReadOnlyList<TokenizerProfile> profiles)
        {
            ArgumentNullException.ThrowIfNull(kv);
            ArgumentNullException.ThrowIfNull(profiles);

            var validationError = Validate(profiles);
            if (validationError is not null)
                throw new ArgumentException(validationError, nameof(profiles));

            kv.Write(Space, ProfilesKey, JsonSerializer.Serialize(profiles));
        }

        public static string? GetActiveId(IKVDataService kv)
        {
            ArgumentNullException.ThrowIfNull(kv);
            return kv.Read(Space, ActiveKey);
        }

        public static void SetActive(IKVDataService kv, string id)
        {
            ArgumentNullException.ThrowIfNull(kv);
            ArgumentNullException.ThrowIfNull(id);
            kv.Write(Space, ActiveKey, id);
        }

        /// <summary>读取配置列表；旧版单路径数据会在首次读取时迁移成一条 default 配置。</summary>
        public static List<TokenizerProfile> EnsureMigrated(IKVDataService kv) => EnsureMigrated(kv, out _);

        /// <summary>读取配置列表并把数据损坏等错误通过 error 返回给调用方。</summary>
        public static List<TokenizerProfile> EnsureMigrated(IKVDataService kv, out string? error)
        {
            ArgumentNullException.ThrowIfNull(kv);
            error = null;

            var rawProfiles = kv.Read(Space, ProfilesKey);
            if (rawProfiles is not null)
                return Parse(rawProfiles, out error);

            var legacyPath = kv.Read(Space, LegacyPathKey);
            if (string.IsNullOrWhiteSpace(legacyPath))
                return [];

            var profile = new TokenizerProfile
            {
                Id = DefaultProfileId,
                Name = "Default",
                ModelPath = legacyPath
            };
            var migrated = new List<TokenizerProfile> { profile };

            try
            {
                // profiles 键本身就是迁移完成标记：之后即使保存为空列表也不会再走旧数据分支。
                Save(kv, migrated);
                SetActive(kv, profile.Id);
            }
            catch (Exception ex)
            {
                error = $"无法迁移旧版 Tokenizer 配置：{ex.Message}";
                return [];
            }

            return migrated;
        }

        /// <summary>
        /// 校验配置结构。设置面板保存与读取共用同一判定，避免两边规则不一致。
        /// 返回错误说明，null 表示合法。
        /// </summary>
        public static string? Validate(IReadOnlyList<TokenizerProfile>? profiles)
        {
            if (profiles is null)
                return "Tokenizer 配置列表不能为空。";

            var ids = new HashSet<string>(StringComparer.Ordinal);

            foreach (var profile in profiles)
            {
                if (profile is null)
                    return "Tokenizer 配置列表包含空项。";

                if (string.IsNullOrWhiteSpace(profile.Id))
                    return "Tokenizer 配置 ID 不能为空。";

                if (!string.Equals(profile.Id, profile.Id.Trim(), StringComparison.Ordinal))
                    return $"Tokenizer 配置 ID '{profile.Id}' 不能包含首尾空白。";

                if (!ids.Add(profile.Id))
                    return $"Tokenizer 配置 ID '{profile.Id}' 重复。";

                if (profile.Name is null)
                    return $"Tokenizer 配置 '{profile.Id}' 的名称不能为 null。";

                if (profile.ModelPath is null)
                    return $"Tokenizer 配置 '{profile.Id}' 的模型路径不能为 null。";
            }

            return null;
        }

        private static List<TokenizerProfile> Parse(string raw, out string? error)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Tokenizer 配置数据为空，无法解析。";
                return [];
            }

            List<TokenizerProfile>? profiles;
            try
            {
                profiles = JsonSerializer.Deserialize<List<TokenizerProfile>>(raw);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                error = $"Tokenizer 配置数据损坏，无法解析：{ex.Message}";
                return [];
            }

            if (profiles is null)
            {
                error = "Tokenizer 配置数据无法解析为配置列表。";
                return [];
            }

            var validationError = Validate(profiles);
            if (validationError is not null)
            {
                error = validationError;
                return [];
            }

            return profiles;
        }

        public static string NewId() => Guid.NewGuid().ToString("N")[..8];
    }

    /// <summary>把 Tokenizer 配置暴露成节点编辑器的下拉选项。</summary>
    public sealed class TokenizerProfileOptionsProvider : INodePropertyOptionsProvider
    {
        public string Key => "tokenizer_profiles";

        public IReadOnlyList<NodePropertyOption> GetOptions(IServiceProvider services)
        {
            if (services.GetService(typeof(IKVDataService)) is not IKVDataService kv)
            {
                OptionsProviderLog.Error(services, GetType(),
                    $"选项提供者 {Key} 需要 IKVDataService，但服务容器里没有注册；该属性的选项将为空。");
                return [];
            }

            List<TokenizerProfile> profiles;
            try
            {
                profiles = TokenizerProfileStore.EnsureMigrated(kv, out var error);
                if (error is not null)
                {
                    OptionsProviderLog.Error(services, GetType(),
                        $"加载 Tokenizer 配置下拉选项失败：{error}");
                    return [];
                }
            }
            catch (Exception ex)
            {
                OptionsProviderLog.Error(services, GetType(), ex,
                    "读取 Tokenizer 配置失败，节点属性「Tokenizer 配置」的选项将为空。");
                return [];
            }

            if (profiles.Count == 0)
                return [];

            var activeId = TokenizerProfileStore.GetActiveId(kv);
            var untitled = OptionsProviderLoc.Get(services, "config_ui.untitled", "Untitled");
            var noPath = OptionsProviderLoc.Get(services, "options.tokenizer.no_path", "No model path configured");

            return profiles.Select(profile =>
            {
                var label = string.IsNullOrWhiteSpace(profile.Name) ? untitled : profile.Name;
                if (string.Equals(profile.Id, activeId, StringComparison.Ordinal))
                    label += " ★";

                var description = string.IsNullOrWhiteSpace(profile.ModelPath) ? noPath : profile.ModelPath;

                return new NodePropertyOption(
                    profile.Id,
                    label,
                    null,
                    description,
                    [profile.Id, profile.Name, profile.ModelPath]);
            }).ToList();
        }
    }
}
