using System;
using System.Collections.Generic;
using System.Linq;
using SharperLLM.API;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 高级编辑提交的完整可编辑字段快照。
	/// <para>
	/// 不包含树结构字段（<see cref="Message.ParentId"/>、<see cref="Message.Children"/>、
	/// <see cref="Message.ActiveChildId"/>）：它们必须通过 <see cref="Chat"/> 的树操作维护。
	/// 也不包含运行时字段（<see cref="Message.GenerationTarget"/>、<see cref="Message.IsContinuation"/>）。
	/// </para>
	/// </summary>
	public sealed class MessageEditDraft
	{
		/// <summary>
		/// 就地保存时使用的新消息 Id（必须非空且在当前对话内唯一）。
		/// 保存为新分支时忽略此值，由模型分配新的 Id。
		/// </summary>
		public Guid Id { get; set; }

		public string Sender { get; set; } = global::ShimmerChatLib.Sender.User;

		public DateTime Timestamp { get; set; }

		public string Content { get; set; } = string.Empty;

		public string? Thinking { get; set; }

		public string? ApiMessageId { get; set; }

		public List<ToolCall>? ToolCalls { get; set; }

		public List<MessageImage>? Images { get; set; }

		public Dictionary<string, object>? CustomProperties { get; set; }

		public Dictionary<string, string>? ProviderData { get; set; }

		public Dictionary<string, object>? GenerationMetadata { get; set; }

		public Dictionary<string, object> Metadata { get; set; } = new();

		/// <summary>从消息当前状态生成一份不共享可变集合的草稿，供编辑器继续修改。</summary>
		public static MessageEditDraft FromMessage(Message message)
		{
			ArgumentNullException.ThrowIfNull(message);
			return new MessageEditDraft
			{
				Id = message.Id,
				Sender = message.sender,
				Timestamp = message.timestamp,
				Content = message.Content,
				Thinking = message.Thinking,
				ApiMessageId = message.ApiMessageId,
				ToolCalls = message.ToolCalls?.Select(call => new ToolCall
				{
					name = call.name,
					id = call.id,
					arguments = call.arguments,
					index = call.index
				}).ToList(),
				Images = message.Images?.Select(image => new MessageImage
				{
					MimeType = image.MimeType,
					Base64 = image.Base64,
					FileName = image.FileName
				}).ToList(),
				CustomProperties = message.CustomProperties == null
					? null
					: new Dictionary<string, object>(message.CustomProperties),
				ProviderData = message.ProviderData == null
					? null
					: new Dictionary<string, string>(message.ProviderData),
				GenerationMetadata = message.GenerationMetadata == null
					? null
					: new Dictionary<string, object>(message.GenerationMetadata),
				Metadata = new Dictionary<string, object>(message.Metadata)
			};
		}
	}
}
