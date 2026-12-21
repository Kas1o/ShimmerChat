namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 消息编辑（就地保存、保存为新分支、高级编辑）的结果。
	/// 失败时原消息与消息树保持不变，界面必须把失败原因提示给用户。
	/// </summary>
	public sealed record MessageEditResult(
		bool Success,
		Message? Message = null,
		string? ErrorCode = null,
		string? ErrorMessage = null)
	{
		public static MessageEditResult Ok(Message message) => new(true, message);

		public static MessageEditResult Fail(string errorCode, string errorMessage)
			=> new(false, null, errorCode, errorMessage);
	}

	/// <summary>消息编辑的集中错误码，避免界面与宿主各写一套字符串。</summary>
	public static class MessageEditErrorCodes
	{
		/// <summary>源消息已不在当前对话中（例如界面持有的是过期节点）。</summary>
		public const string InvalidSource = "chat.edit.invalid_source";

		/// <summary>当前对话正在生成，不能修改消息或切换活动分支。</summary>
		public const string GenerationActive = "chat.edit.generation_active";

		/// <summary>高级编辑草稿未通过校验。</summary>
		public const string InvalidDraft = "chat.edit.invalid_draft";

		/// <summary>新分支或修改未能写入消息存储；内存中的修改已回滚。</summary>
		public const string StorageFailure = "chat.edit.storage_failure";
	}
}
