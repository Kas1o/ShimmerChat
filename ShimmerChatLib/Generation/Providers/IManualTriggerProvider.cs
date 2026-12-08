using System.Collections.Generic;

namespace ShimmerChatLib.Generation
{
    /// <summary>
    /// 可选能力：生成提供器支持 UI「立即触发」时实现。
    ///
    /// 手动触发的初始消息与定时触发一样由提供器自行构造，因此可以返回任意条数、
    /// 任意发送者的消息。宿主只负责创建 Chat、落库并执行生成。
    /// 未实现此接口的提供器不提供手动触发入口（UI 会禁用按钮）。
    /// </summary>
    public interface IManualTriggerProvider
    {
        /// <summary>
        /// 构造本次手动触发写入新 Chat 的初始消息。
        /// 返回空集合表示不写入任何消息，直接生成。
        /// </summary>
        IReadOnlyList<Message> CreateManualTriggerMessages();
    }
}
