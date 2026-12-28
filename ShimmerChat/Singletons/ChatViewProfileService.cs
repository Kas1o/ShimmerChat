using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using ShimmerChatBuiltin.ChatView.Standard;
using ShimmerChatLib;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Singletons
{
	/// <summary>
	/// 对话界面配置文件的宿主服务：负责持久化 CRUD、默认配置文件的懒创建，
	/// 以及把 Agent 选择的配置文件解析成实际渲染的界面 + 强类型配置。
	/// <para>
	/// 解析永不静默替换：缺失配置文件 / 基底界面未注册 / 配置损坏时回退到默认配置文件或默认配置，
	/// 同时在 <see cref="ResolvedChatView.Issue"/> 中返回原因并记录日志，由聊天页展示告警。
	/// </para>
	/// </summary>
	public sealed class ChatViewProfileService : IChatViewProfileService
	{
		private readonly IKVDataService _kv;
		private readonly IChatViewRegistry _views;
		private readonly ILocService _loc;
		private readonly ILogger<ChatViewProfileService> _logger;
		private readonly object _gate = new();
		private List<ChatViewProfile>? _profiles;

		public ChatViewProfileService(
			IKVDataService kv,
			IChatViewRegistry views,
			ILocService loc,
			ILogger<ChatViewProfileService> logger)
		{
			_kv = kv;
			_views = views;
			_loc = loc;
			_logger = logger;
		}

		public IReadOnlyList<ChatViewProfile> GetAll()
		{
			lock (_gate)
			{
				return OrderProfiles(EnsureLoaded()).Select(p => p.Clone()).ToList();
			}
		}

		public ChatViewProfile? GetById(string? id)
		{
			if (string.IsNullOrWhiteSpace(id)) return null;
			lock (_gate)
			{
				return EnsureLoaded().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal))?.Clone();
			}
		}

		public ChatViewProfileResult Create(string name, string baseViewId)
		{
			var cleanName = NormalizeName(name);
			if (cleanName == null)
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.InvalidName,
					"Profile name must not be empty.");

			var view = _views.GetById(baseViewId);
			if (view == null)
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.UnknownBaseView,
					$"Base chat view '{baseViewId}' is not registered.");

			string configJson;
			try
			{
				configJson = ChatViewConfigCodec.Serialize(ChatViewConfigCodec.CreateDefault(view));
			}
			catch (Exception ex)
			{
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.InvalidConfig, ex.Message);
			}

			lock (_gate)
			{
				try
				{
					var current = EnsureLoaded();
					var created = new ChatViewProfile
					{
						Id = Guid.NewGuid().ToString("N"),
						Name = cleanName,
						BaseViewId = view.Id,
						ConfigJson = configJson
					};
					var updated = new List<ChatViewProfile>(current) { created };
					Persist(updated);
					_profiles = updated;
					return ChatViewProfileResult.Ok(created.Clone());
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[ChatViewProfileService] Failed to create chat view profile.");
					return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.StorageFailure, ex.Message);
				}
			}
		}

		public ChatViewProfileResult Clone(string sourceProfileId, string name)
		{
			var cleanName = NormalizeName(name);
			if (cleanName == null)
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.InvalidName,
					"Profile name must not be empty.");

			lock (_gate)
			{
				try
				{
					var current = EnsureLoaded();
					var source = current.FirstOrDefault(p => string.Equals(p.Id, sourceProfileId, StringComparison.Ordinal));
					if (source == null)
						return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.NotFound,
							$"Chat view profile '{sourceProfileId}' does not exist.");

					if (!ChatViewConfigCodec.TryDeserialize(
							_views.GetById(source.BaseViewId)
								?? throw new InvalidOperationException(
									$"Base chat view '{source.BaseViewId}' is not registered."),
							source.ConfigJson, out _, out var configError))
					{
						return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.InvalidConfig,
							configError ?? "The source profile config is invalid.");
					}

					var cloned = new ChatViewProfile
					{
						Id = Guid.NewGuid().ToString("N"),
						Name = cleanName,
						BaseViewId = source.BaseViewId,
						ConfigJson = source.ConfigJson
					};
					var updated = new List<ChatViewProfile>(current) { cloned };
					Persist(updated);
					_profiles = updated;
					return ChatViewProfileResult.Ok(cloned.Clone());
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[ChatViewProfileService] Failed to clone chat view profile '{SourceId}'.",
						sourceProfileId);
					if (ex is InvalidOperationException)
						return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.UnknownBaseView, ex.Message);
					return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.StorageFailure, ex.Message);
				}
			}
		}

		public ChatViewProfileResult Update(ChatViewProfile profile)
		{
			if (profile == null)
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.NotFound, "Profile is null.");

			var cleanName = NormalizeName(profile.Name);
			if (cleanName == null)
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.InvalidName,
					"Profile name must not be empty.");

			var view = _views.GetById(profile.BaseViewId);
			if (view == null)
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.UnknownBaseView,
					$"Base chat view '{profile.BaseViewId}' is not registered.");

			if (!ChatViewConfigCodec.TryDeserialize(view, profile.ConfigJson, out var parsedConfig, out var error))
			{
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.InvalidConfig,
					error ?? "The profile config is invalid.");
			}

			var normalized = new ChatViewProfile
			{
				Id = profile.Id,
				Name = cleanName,
				BaseViewId = view.Id,
				ConfigJson = ChatViewConfigCodec.Serialize(parsedConfig!)
			};

			lock (_gate)
			{
				try
				{
					var current = EnsureLoaded();
					var index = current.FindIndex(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
					if (index < 0)
						return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.NotFound,
							$"Chat view profile '{profile.Id}' does not exist.");

					var updated = new List<ChatViewProfile>(current);
					updated[index] = normalized;
					Persist(updated);
					_profiles = updated;
					return ChatViewProfileResult.Ok(normalized.Clone());
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[ChatViewProfileService] Failed to update chat view profile '{ProfileId}'.",
						profile.Id);
					return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.StorageFailure, ex.Message);
				}
			}
		}

		public ChatViewProfileResult Delete(string profileId)
		{
			if (string.Equals(profileId, ChatViewProfile.DefaultId, StringComparison.Ordinal))
				return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.DefaultProtected,
					"The default chat view profile cannot be deleted.");

			lock (_gate)
			{
				try
				{
					var current = EnsureLoaded();
					var index = current.FindIndex(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
					if (index < 0)
						return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.NotFound,
							$"Chat view profile '{profileId}' does not exist.");

					var removed = current[index];
					var updated = new List<ChatViewProfile>(current);
					updated.RemoveAt(index);
					Persist(updated);
					_profiles = updated;
					return ChatViewProfileResult.Ok(removed.Clone());
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[ChatViewProfileService] Failed to delete chat view profile '{ProfileId}'.",
						profileId);
					return ChatViewProfileResult.Fail(ChatViewProfileErrorCode.StorageFailure, ex.Message);
				}
			}
		}

		public ResolvedChatView ResolveForAgent(Agent agent) => Resolve(agent.ChatViewProfileId);

		public ResolvedChatView Resolve(string? profileId)
		{
			var requestedId = string.IsNullOrWhiteSpace(profileId)
				? ChatViewProfile.DefaultId
				: profileId!;

			List<ChatViewProfile> profiles;
			lock (_gate)
			{
				try
				{
					profiles = new List<ChatViewProfile>(EnsureLoaded());
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[ChatViewProfileService] Chat view profile store is unreadable; " +
						"using the default profile in memory.");
					return ResolveWithEphemeralDefault(ex.Message);
				}
			}

			var requested = profiles.FirstOrDefault(p => string.Equals(p.Id, requestedId, StringComparison.Ordinal));
			if (requested == null)
			{
				_logger.LogWarning(
					"[ChatViewProfileService] Agent references missing chat view profile '{ProfileId}'; " +
					"falling back to the default profile.", requestedId);
				var def = profiles.FirstOrDefault(p => p.Id == ChatViewProfile.DefaultId) ?? BuildDefaultProfile();
				var fallback = ResolveProfile(def, allowDefaultFallback: false);
				return fallback.Issue == ChatViewResolutionIssue.None
					? fallback with { Issue = ChatViewResolutionIssue.ProfileMissing, IssueDetail = requestedId }
					: fallback;
			}

			return ResolveProfile(requested, allowDefaultFallback: true);
		}

		private ResolvedChatView ResolveWithEphemeralDefault(string storageError)
		{
			var def = BuildDefaultProfile();
			var resolved = ResolveProfile(def, allowDefaultFallback: false);
			return resolved.Issue == ChatViewResolutionIssue.None
				? resolved with { Issue = ChatViewResolutionIssue.ProfileStoreInvalid, IssueDetail = storageError }
				: resolved with
				{
					IssueDetail = string.IsNullOrEmpty(resolved.IssueDetail)
						? storageError
						: $"{storageError}; {resolved.IssueDetail}"
				};
		}

		private ResolvedChatView ResolveProfile(ChatViewProfile profile, bool allowDefaultFallback)
		{
			var view = _views.GetById(profile.BaseViewId);
			if (view == null)
			{
				if (allowDefaultFallback && profile.Id != ChatViewProfile.DefaultId)
				{
					_logger.LogWarning(
						"[ChatViewProfileService] Chat view profile '{ProfileId}' uses unregistered base view " +
						"'{BaseViewId}'; falling back to the default profile.",
						profile.Id, profile.BaseViewId);
					var def = TryLoadDefaultForFallback() ?? BuildDefaultProfile();
					var fallback = ResolveProfile(def, allowDefaultFallback: false);
					return fallback.Issue == ChatViewResolutionIssue.None
						? fallback with
						{
							Issue = ChatViewResolutionIssue.BaseViewMissing,
							IssueDetail = $"{profile.Name} ({profile.Id}) → {profile.BaseViewId}"
						}
						: fallback;
				}

				if (profile.Id == ChatViewProfile.DefaultId)
				{
					var registryDefault = _views.GetDefault();
					if (registryDefault != null && !string.Equals(registryDefault.Id, profile.BaseViewId, StringComparison.Ordinal))
					{
						_logger.LogWarning(
							"[ChatViewProfileService] Default profile base view '{BaseViewId}' is unregistered; " +
							"falling back to registered default view '{FallbackViewId}' with its default config.",
							profile.BaseViewId, registryDefault.Id);
						var fallbackConfig = TryCreateDefaultConfig(registryDefault);
						return new ResolvedChatView(
							profile,
							registryDefault,
							fallbackConfig,
							ChatViewResolutionIssue.BaseViewMissing,
							$"{profile.Name} ({profile.Id}) → {profile.BaseViewId}");
					}
				}

				_logger.LogError(
					"[ChatViewProfileService] Chat view profile '{ProfileId}' uses unregistered base view " +
					"'{BaseViewId}' and no fallback view is available.",
					profile.Id, profile.BaseViewId);
				return new ResolvedChatView(
					profile,
					null,
					null,
					ChatViewResolutionIssue.BaseViewMissing,
					$"{profile.Name} ({profile.Id}) → {profile.BaseViewId}");
			}

			if (!ChatViewConfigCodec.TryDeserialize(view, profile.ConfigJson, out var config, out var configError))
			{
				_logger.LogWarning(
					"[ChatViewProfileService] Chat view profile '{ProfileId}' has an invalid config for view " +
					"'{ViewId}': {Error}",
					profile.Id, view.Id, configError);

				if (allowDefaultFallback && profile.Id != ChatViewProfile.DefaultId)
				{
					var def = TryLoadDefaultForFallback() ?? BuildDefaultProfile();
					var fallback = ResolveProfile(def, allowDefaultFallback: false);
					return fallback.Issue == ChatViewResolutionIssue.None
						? fallback with
						{
							Issue = ChatViewResolutionIssue.ConfigInvalid,
							IssueDetail = $"{profile.Name} ({profile.Id}): {configError}"
						}
						: fallback;
				}

				var defaultConfig = TryCreateDefaultConfig(view);
				return new ResolvedChatView(
					profile,
					view,
					defaultConfig,
					ChatViewResolutionIssue.ConfigInvalid,
					$"{profile.Name} ({profile.Id}): {configError}");
			}

			return new ResolvedChatView(
				profile,
				view,
				config!,
				ChatViewResolutionIssue.None,
				null);
		}

		private ChatViewProfile? TryLoadDefaultForFallback()
		{
			lock (_gate)
			{
				try
				{
					return EnsureLoaded()
						.FirstOrDefault(p => p.Id == ChatViewProfile.DefaultId)?
						.Clone();
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[ChatViewProfileService] Failed to load the default profile for fallback.");
					return null;
				}
			}
		}

		private IChatViewConfig? TryCreateDefaultConfig(ChatViewInfo view)
		{
			try
			{
				return ChatViewConfigCodec.CreateDefault(view);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "[ChatViewProfileService] Failed to create default config for view '{ViewId}'.",
					view.Id);
				return null;
			}
		}

		// 调用方必须持有 _gate。
		private List<ChatViewProfile> EnsureLoaded()
		{
			if (_profiles != null) return _profiles;

			var loaded = ChatViewProfileStore.ReadAll(_kv);
			if (loaded.All(p => !string.Equals(p.Id, ChatViewProfile.DefaultId, StringComparison.Ordinal)))
			{
				var def = BuildDefaultProfile();
				var updated = new List<ChatViewProfile>(loaded.Count + 1) { def };
				updated.AddRange(loaded);
				ChatViewProfileStore.WriteAll(_kv, updated);
				loaded = updated;
			}

			_profiles = loaded;
			return loaded;
		}

		private void Persist(List<ChatViewProfile> profiles)
			=> ChatViewProfileStore.WriteAll(_kv, profiles);

		private ChatViewProfile BuildDefaultProfile()
		{
			var view = _views.GetDefault();
			var baseViewId = view?.Id ?? string.Empty;
			var config = view == null
				? new EmptyChatViewConfig()
				: ChatViewConfigCodec.CreateDefault(view);

			// 三个默认展开选项从杂项设置移动到标准界面配置：默认配置首次创建时读取旧 KV 键一次，
			// 之后完全由配置文件自身承载，不再回读旧键。
			if (config is StandardChatViewConfig standard)
			{
				standard.ThinkingExpandedByDefault = ReadLegacyExpanded("thinking_collapsed");
				standard.ToolCallExpandedByDefault = ReadLegacyExpanded("toolcall_collapsed");
				standard.ToolResultExpandedByDefault = ReadLegacyExpanded("toolresult_collapsed");
			}

			return new ChatViewProfile
			{
				Id = ChatViewProfile.DefaultId,
				Name = _loc["chatview.profile.default_name"],
				BaseViewId = baseViewId,
				ConfigJson = ChatViewConfigCodec.Serialize(config)
			};
		}

		private bool ReadLegacyExpanded(string key)
		{
			var raw = _kv.Read("App", key);
			return bool.TryParse(raw, out var collapsed) && !collapsed;
		}

		private static List<ChatViewProfile> OrderProfiles(IEnumerable<ChatViewProfile> profiles)
			=> profiles
				.OrderBy(p => p.Id == ChatViewProfile.DefaultId ? 0 : 1)
				.ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(p => p.Id, StringComparer.Ordinal)
				.ToList();

		private static string? NormalizeName(string? name)
		{
			var trimmed = name?.Trim();
			return string.IsNullOrEmpty(trimmed) ? null : trimmed;
		}
	}
}
