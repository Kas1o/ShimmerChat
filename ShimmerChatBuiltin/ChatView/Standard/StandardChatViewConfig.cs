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
/// 标准对话界面的配置文件选项。原杂项设置里的三个默认折叠开关在这里改成正向的默认展开开关，
/// 默认全部折叠以保持旧默认行为；工具调用的普通 / 聚合展示也在这里选择。
/// </summary>
public sealed class StandardChatViewConfig : IChatViewConfig
{
	public bool ThinkingExpandedByDefault { get; set; }

	public bool ToolCallExpandedByDefault { get; set; }

	public bool ToolResultExpandedByDefault { get; set; }

	[JsonConverter(typeof(StringEnumConverter))]
	public StandardToolCallDisplayMode ToolCallDisplayMode { get; set; } = StandardToolCallDisplayMode.Normal;
}
