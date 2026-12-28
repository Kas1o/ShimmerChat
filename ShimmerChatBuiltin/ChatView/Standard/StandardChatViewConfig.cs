using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using ShimmerChatLib.ChatView;

namespace ShimmerChatBuiltin.ChatView.Standard;

/// <summary>标准对话界面里工具调用循环的展示方式。</summary>
public enum StandardToolCallDisplayMode
{
	/// <summary>普通：逐条消息渲染，一条消息一个气泡。</summary>
	Normal,

	/// <summary>聚合：连续的 AI / 工具结果消息合并为一个回合气泡，工具调用集中到可折叠的活动块。</summary>
	Aggregated
}

/// <summary>
/// 标准对话界面的配置文件选项。原杂项设置里的三个默认折叠开关在这里改成正向的默认展开开关；
/// 工具调用的普通 / 聚合展示与消息外观也在这里选择。
/// 中央内容区宽度属于窗口级显示偏好，由对话页直接拖拽并保存到 KV，不放进可复制的配置文件。
/// </summary>
public sealed class StandardChatViewConfig : IChatViewConfig
{
	public bool ThinkingExpandedByDefault { get; set; }

	public bool ToolCallExpandedByDefault { get; set; }

	public bool ToolResultExpandedByDefault { get; set; }

	[JsonConverter(typeof(StringEnumConverter))]
	public StandardToolCallDisplayMode ToolCallDisplayMode { get; set; } = StandardToolCallDisplayMode.Normal;

	/// <summary>
	/// 是否用卡片气泡包裹 AI 回复。默认关闭，让回复直接铺在背景上，
	/// 长文本、代码与宽表格能充分利用中央内容区。
	/// </summary>
	public bool AiBubbleEnabled { get; set; }

	/// <summary>
	/// 是否在用户消息头部显示用户名。默认关闭，避免昵称干扰阅读；
	/// 分支导航与消息操作不受此开关影响。
	/// </summary>
	public bool ShowUserName { get; set; }

	/// <summary>
	/// 是否在 AI 消息与聚合回合头部显示 Agent 名称。默认开启以保持原有称呼，
	/// 关闭后仅隐藏助手名称标签，正文、思考、分支与消息操作不受影响。
	/// </summary>
	public bool ShowAgentName { get; set; } = true;
}
