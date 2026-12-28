using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using ShimmerChatLib.Interface;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 可复用的对话界面配置文件。Agent 只引用配置文件 Id；
	/// 配置文件自身再选择一个已注册的对话界面作为基底，并携带该界面的配置 JSON。
	/// </summary>
	public sealed class ChatViewProfile
	{
		/// <summary>内置默认配置文件 Id。Agent 未指定配置文件时使用它，且它不可删除。</summary>
		public const string DefaultId = "default";

		/// <summary>配置文件稳定标识。</summary>
		public string Id { get; set; } = string.Empty;

		/// <summary>用户可见名称。</summary>
		public string Name { get; set; } = string.Empty;

		/// <summary>基底对话界面 Id（<see cref="ChatViewAttribute.Id"/>）。</summary>
		public string BaseViewId { get; set; } = string.Empty;

		/// <summary>
		/// 基底界面配置的 JSON。具体类型由 <see cref="ChatViewInfo.ConfigType"/> 决定，
		/// 空白按空对象处理（即使用该配置类型的默认值）。
		/// </summary>
		public string ConfigJson { get; set; } = "{}";

		public ChatViewProfile Clone() => new()
		{
			Id = Id,
			Name = Name,
			BaseViewId = BaseViewId,
			ConfigJson = ConfigJson
		};
	}

	/// <summary>
	/// 对话界面配置文件的存储位置与序列化。与 <c>PipelinePresetStore</c> 一样是唯一入口，
	/// 调用方不得再手写 ("SpaceId","Key") 字符串。
	/// </summary>
	public static class ChatViewProfileStore
	{
		public const string SpaceId = "ChatViewProfiles";
		public const string StoreKey = "profiles";

		/// <summary>
		/// 读取全部配置文件。存储缺失按「尚未创建」处理；JSON 损坏或包含空条目时
		/// 抛出 <see cref="JsonException"/>，由调用方显式失败或记录并回退。
		/// </summary>
		public static List<ChatViewProfile> ReadAll(IKVDataService kv)
		{
			var json = kv.Read(SpaceId, StoreKey);
			if (string.IsNullOrWhiteSpace(json))
				return [];

			var profiles = JsonConvert.DeserializeObject<List<ChatViewProfile?>>(json)
				?? throw new JsonException("Chat view profile store does not contain a profile list.");

			var result = new List<ChatViewProfile>(profiles.Count);
			var seenIds = new HashSet<string>(StringComparer.Ordinal);
			foreach (var profile in profiles)
			{
				if (profile is null)
					throw new JsonException("Chat view profile store contains a null profile.");
				if (string.IsNullOrWhiteSpace(profile.Id))
					throw new JsonException("Chat view profile store contains a profile without an id.");
				if (profile.Name is null || profile.BaseViewId is null || profile.ConfigJson is null)
					throw new JsonException(
						$"Chat view profile '{profile.Id}' has a null name, base view id or config.");
				if (!seenIds.Add(profile.Id))
					throw new JsonException($"Chat view profile store contains duplicate id '{profile.Id}'.");
				result.Add(profile);
			}

			return result;
		}

		/// <summary>整体覆盖写回全部配置文件（调用方负责保证读改写互斥）。</summary>
		public static void WriteAll(IKVDataService kv, IReadOnlyList<ChatViewProfile> profiles)
		{
			kv.Write(SpaceId, StoreKey, JsonConvert.SerializeObject(profiles, Formatting.Indented));
		}
	}

	/// <summary>
	/// 对话界面配置的默认实例化、序列化与解析。
	/// </summary>
	public static class ChatViewConfigCodec
	{
		/// <summary>按界面声明的配置类型创建默认配置。</summary>
		public static IChatViewConfig CreateDefault(ChatViewInfo view)
		{
			if (!typeof(IChatViewConfig).IsAssignableFrom(view.ConfigType))
				throw new InvalidOperationException(
					$"Chat view '{view.Id}' config type {view.ConfigType.FullName} does not implement {nameof(IChatViewConfig)}.");

			var instance = Activator.CreateInstance(view.ConfigType) as IChatViewConfig
				?? throw new InvalidOperationException(
					$"Chat view '{view.Id}' config type {view.ConfigType.FullName} could not be created.");
			return instance;
		}

		/// <summary>把配置对象序列化为存储 JSON。</summary>
		public static string Serialize(IChatViewConfig config)
		{
			if (config is null) throw new ArgumentNullException(nameof(config));
			return JsonConvert.SerializeObject(config, Formatting.None);
		}

		/// <summary>
		/// 把配置 JSON 反序列化为界面声明的配置类型。
		/// 非法 JSON / 类型不匹配返回 false 并给出错误信息，不静默替换成默认值。
		/// </summary>
		public static bool TryDeserialize(ChatViewInfo view, string? json,
			out IChatViewConfig? config, out string? error)
		{
			config = null;
			error = null;
			var raw = string.IsNullOrWhiteSpace(json) ? "{}" : json!;

			try
			{
				var value = JsonConvert.DeserializeObject(raw, view.ConfigType);
				if (value is IChatViewConfig typed)
				{
					config = typed;
					return true;
				}

				error = $"Expected a {view.ConfigType.FullName} object for chat view '{view.Id}'.";
				return false;
			}
			catch (Exception ex)
			{
				error = ex.Message;
				return false;
			}
		}
	}

	/// <summary>解析配置文件 / 基底界面 / 配置失败时的显式回退原因。</summary>
	public enum ChatViewResolutionIssue
	{
		None,
		ProfileMissing,
		ProfileStoreInvalid,
		BaseViewMissing,
		ConfigInvalid
	}

	/// <summary>
	/// 解析结果。即使发生回退也总是尽量给出可渲染的 Profile / View / Config，
	/// 同时通过 <see cref="Issue"/> 与 <see cref="IssueDetail"/> 明示发生了什么，
	/// 调用方必须展示该告警而不是假装使用成功。
	/// </summary>
	public sealed record ResolvedChatView(
		ChatViewProfile Profile,
		ChatViewInfo? View,
		IChatViewConfig? Config,
		ChatViewResolutionIssue Issue,
		string? IssueDetail);

	/// <summary>配置文件操作的结果错误码。</summary>
	public enum ChatViewProfileErrorCode
	{
		NotFound,
		DefaultProtected,
		InvalidName,
		UnknownBaseView,
		InvalidConfig,
		StorageFailure
	}

	/// <summary>配置文件创建 / 更新 / 克隆 / 删除的显式结果。</summary>
	public sealed record ChatViewProfileResult(
		bool Success,
		ChatViewProfile? Profile,
		ChatViewProfileErrorCode? ErrorCode,
		string? ErrorMessage)
	{
		public static ChatViewProfileResult Ok(ChatViewProfile profile)
			=> new(true, profile, null, null);

		public static ChatViewProfileResult Fail(ChatViewProfileErrorCode code, string message)
			=> new(false, null, code, message);
	}

	/// <summary>
	/// 对话界面配置文件服务：持久化 CRUD 与按 Agent / 配置文件 Id 解析出实际渲染的界面和配置。
	/// </summary>
	public interface IChatViewProfileService
	{
		/// <summary>全部配置文件（默认配置文件在前）。存储损坏时抛出异常，由调用方显式处理。</summary>
		IReadOnlyList<ChatViewProfile> GetAll();

		/// <summary>按 Id 查找配置文件；不存在返回 null。</summary>
		ChatViewProfile? GetById(string? id);

		ChatViewProfileResult Create(string name, string baseViewId);

		ChatViewProfileResult Clone(string sourceProfileId, string name);

		ChatViewProfileResult Update(ChatViewProfile profile);

		ChatViewProfileResult Delete(string profileId);

		/// <summary>按 Agent 选择的配置文件解析。遗留的 <see cref="Agent.ChatViewId"/> 不参与。</summary>
		ResolvedChatView ResolveForAgent(Agent agent);

		/// <summary>按配置文件 Id 解析；空值使用默认配置文件。</summary>
		ResolvedChatView Resolve(string? profileId);
	}
}
