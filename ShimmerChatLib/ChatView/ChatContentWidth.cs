using System.Globalization;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 对话页中央内容区的宽度约束。持久化的宽度属于窗口级显示偏好（KV App 空间），
	/// 与可复制的对话界面配置文件分开保存。
	/// </summary>
	public static class ChatContentWidth
	{
		public const int Min = 480;
		public const int Max = 1600;
		public const int Default = 960;
		public const int KeyboardStep = 32;

		/// <summary>读取旧 KV 值时使用的不随界面语言变化的固定存储键。</summary>
		public const string SpaceId = "App";
		public const string Key = "chat_content_width";

		public static bool IsValid(int value) => value is >= Min and <= Max;

		/// <summary>
		/// 解析持久化的宽度文本。合法范围外的数字、非数字或空文本都返回 false，
		/// 由调用方记录告警并显式回退到默认宽度。
		/// </summary>
		public static bool TryParse(string? raw, out int width)
		{
			if (!string.IsNullOrEmpty(raw)
				&& int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
				&& IsValid(parsed))
			{
				width = parsed;
				return true;
			}

			width = Default;
			return false;
		}

		public static string Format(int width) => width.ToString(CultureInfo.InvariantCulture);
	}
}
