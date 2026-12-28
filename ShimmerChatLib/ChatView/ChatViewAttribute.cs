using System;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 对话界面元数据。标记在实现 <see cref="IChatView"/> 的 Blazor 组件上，
	/// 该组件即注册为一个可供配置文件作为基底的对话界面（内置与插件同等地位）。
	/// 所有 *Key 属性均为本地化 Key，由 LocService 解析为显示字符串。
	/// </summary>
	[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
	public class ChatViewAttribute : Attribute
	{
		/// <summary>
		/// 界面稳定标识。<see cref="ChatViewProfile.BaseViewId"/> 引用此值，
		/// 因此重命名组件类型不应改变它。
		/// </summary>
		public string Id { get; }

		/// <summary>界面名称本地化 Key（建议前缀 "chatview."）。</summary>
		public string NameKey { get; }

		/// <summary>界面描述本地化 Key（可选）。</summary>
		public string? DescriptionKey { get; init; }

		/// <summary>界面图标（可选）。</summary>
		public string Icon { get; init; } = "💬";

		/// <summary>选择列表中的排序权重（越小越靠前）。</summary>
		public int Order { get; init; }

		/// <summary>
		/// 是否为默认界面。首次创建默认配置文件时用它作为基底。
		/// 多个界面同时声明默认时只取第一个（并记录错误日志）。
		/// </summary>
		public bool IsDefault { get; init; }

		/// <summary>
		/// 该对话界面的配置负载类型，必须实现 <see cref="IChatViewConfig"/> 并具有公共无参构造函数。
		/// 与 <see cref="EditorType"/> 成对声明；二者都缺省仅用于兼容没有配置界面的旧插件。
		/// </summary>
		public Type? ConfigType { get; init; }

		/// <summary>
		/// 编辑该对话界面配置的 Blazor 组件类型，必须继承 <see cref="ChatViewConfigEditorBase"/>。
		/// 与 <see cref="ConfigType"/> 成对声明。
		/// </summary>
		public Type? EditorType { get; init; }

		public ChatViewAttribute(string id, string nameKey)
		{
			if (string.IsNullOrWhiteSpace(id))
				throw new ArgumentException("对话界面 Id 不能为空。", nameof(id));
			if (string.IsNullOrWhiteSpace(nameKey))
				throw new ArgumentException("对话界面 NameKey 不能为空。", nameof(nameKey));

			Id = id;
			NameKey = nameKey;
		}
	}
}
