using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 高级编辑草稿的模型层校验。返回 <c>null</c> 表示通过，否则返回技术原因（由宿主映射为用户可见提示）。
	/// 界面层会先用本地化提示做字段级校验，这里用于兜底，防止插件界面提交非法草稿。
	/// </summary>
	public static class MessageEditDraftValidator
	{
		public static string? Validate(MessageEditDraft? draft, Chat? chat = null, Message? source = null, bool saveAsNewBranch = false)
		{
			if (draft is null) return "draft is null.";
			if (string.IsNullOrWhiteSpace(draft.Sender)) return "sender must not be empty.";
			if (draft.Content is null) return "content must not be null.";
			if (draft.Metadata is null) return "metadata must not be null.";

			if (draft.ToolCalls is { } toolCalls)
			{
				for (int i = 0; i < toolCalls.Count; i++)
				{
					var call = toolCalls[i];
					if (call is null) return $"toolCalls[{i}] is null.";
					if (string.IsNullOrWhiteSpace(call.name)) return $"toolCalls[{i}].name must not be empty.";
					if (string.IsNullOrWhiteSpace(call.id)) return $"toolCalls[{i}].id must not be empty.";
					if (string.IsNullOrWhiteSpace(call.arguments)) continue;
					try
					{
						JToken.Parse(call.arguments);
					}
					catch (JsonException ex)
					{
						return $"toolCalls[{i}].arguments is not valid JSON: {ex.Message}";
					}
				}
			}

			if (draft.Images is { } images)
			{
				for (int i = 0; i < images.Count; i++)
				{
					var image = images[i];
					if (image is null) return $"images[{i}] is null.";
					if (string.IsNullOrWhiteSpace(image.MimeType)) return $"images[{i}].mimeType must not be empty.";
					if (string.IsNullOrEmpty(image.Base64) && string.IsNullOrEmpty(image.FileName))
						return $"images[{i}] must have base64 or fileName.";
				}
			}

			if (draft.ProviderData is { } providerData)
			{
				foreach (var pair in providerData)
				{
					if (pair.Key is null) return "providerData contains a null key.";
					if (pair.Value is null) return $"providerData['{pair.Key}'] must be a string.";
				}
			}

			if (!saveAsNewBranch)
			{
				if (draft.Id == Guid.Empty) return "Id must not be empty.";
				if (chat != null && source != null && draft.Id != source.Id && chat.FindMessage(draft.Id) != null)
					return $"message Id '{draft.Id}' already exists in the chat.";
			}

			return null;
		}
	}
}
