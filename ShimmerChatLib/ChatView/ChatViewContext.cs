using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 对话界面的宿主契约。
	/// <para>
	/// 界面拿到的是<strong>活对象与能力方法</strong>，而不是页面实例：
	/// 宿主只向内暴露这一份契约，界面不持有页面引用，页面的生命周期、内部状态
	/// 与实现细节都不会泄漏出去；同时 <see cref="Chat"/> / <see cref="Agent"/>
	/// 就是宿主正在使用的同一实例（不是快照），因此不会出现界面数据与宿主不同步的问题。
	/// </para>
	/// <para>
	/// 宿主在本上下文失效时（切换对话、重新加载 Agent、切换界面）重建新实例，
	/// 界面不应长期缓存旧上下文。
	/// </para>
	/// </summary>
	public sealed class ChatViewContext
	{
		/// <summary>当前对话（与宿主同一实例）。</summary>
		public required Chat Chat { get; init; }

		/// <summary>当前 Agent（与宿主同一实例）。</summary>
		public required Agent Agent { get; init; }

		/// <summary>当前生效的对话界面配置文件（可能是回退后的默认配置文件）。</summary>
		public required ChatViewProfile Profile { get; init; }

		/// <summary>
		/// 当前配置文件按基底界面声明的 <see cref="ChatViewInfo.ConfigType"/> 反序列化出的强类型配置。
		/// </summary>
		public required IChatViewConfig Config { get; init; }

		/// <summary>按类型取得配置；类型不符说明宿主传参违约，显式抛出。</summary>
		public TConfig GetConfig<TConfig>() where TConfig : class, IChatViewConfig
		{
			if (Config is TConfig typed) return typed;
			throw new InvalidOperationException(
				$"Chat view context expected config {typeof(TConfig).FullName} " +
				$"but received {(Config == null ? "null" : Config.GetType().FullName)}.");
		}

		/// <summary>当前对话的活动路径（即 <see cref="Chat"/>.Messages）；隐藏分支不在这里。</summary>
		public IReadOnlyList<Message> Messages => Chat.Messages;

		/// <summary>返回消息所在分支组的全部同级消息（版本导航使用）。</summary>
		public IReadOnlyList<Message> GetSiblingMessages(Message message) => Chat.GetSiblingMessages(message);

		/// <summary>返回消息在所属分支组中的位置；-1 表示不在当前树中。</summary>
		public int GetSiblingIndex(Message message) => Chat.GetSiblingIndex(message);

		/// <summary>当前是否存在活跃生成（每次读取都取宿主实时状态）。</summary>
		public required Func<bool> IsGenerating { get; init; }

		/// <summary>当前生成阶段 pre / gen / post；null 表示未在生成。</summary>
		public required Func<string?> GenerationPhase { get; init; }

		/// <summary>发送一条纯文本用户消息并启动生成（等价于用户在输入框回车）。</summary>
		public required Func<string, Task> SendAsync { get; init; }

		/// <summary>
		/// 发送一条带图像的用户消息并启动生成。图像为空时等价于 <see cref="SendAsync"/>；
		/// 文本为空但存在图像时同样发送（仅携带图像）。
		/// 传入的是界面已持久化的图像附件，如何解析成请求内容由宿主负责。
		/// </summary>
		public required Func<string, IReadOnlyList<MessageImage>, Task> SendWithImagesAsync { get; init; }

		/// <summary>停止当前生成。</summary>
		public required Func<Task> StopGenerationAsync { get; init; }

		/// <summary>删除单条消息。</summary>
		public required Func<Message, Task> DeleteMessageAsync { get; init; }

		/// <summary>
		/// 删除一组消息（例如删除聚合工具调用回合的整个回合块）。
		/// 可选能力：为 <c>null</c> 时界面应逐条调用 <see cref="DeleteMessageAsync"/> 回退。
		/// </summary>
		public Func<IReadOnlyList<Message>, Task>? DeleteMessagesAsync { get; init; }

		/// <summary>删除该消息及其全部后代分支（Shift + 删除）。</summary>
		public required Func<Message, Task> DeleteMessagesFromAsync { get; init; }

		/// <summary>从该消息重新生成。</summary>
		public required Func<Message, Task> RegenerateFromAsync { get; init; }

		/// <summary>切换到指定同级分支（该消息必须属于当前树）。</summary>
		public required Func<Message, Task> SelectBranchAsync { get; init; }

		/// <summary>
		/// 把对 <paramref name="message"/> 的编辑内容（正文与思考）保存为一条新的同级分支（版本）并选中，
		/// 原消息及其子树保持不变。返回明确结果：失败时原树不变，界面必须提示用户。
		/// 可选能力：为 <c>null</c> 时界面不显示“保存为新分支”入口（兼容未提供该能力的旧宿主）。
		/// </summary>
		public Func<Message, string, string?, Task<MessageEditResult>>? SaveEditAsBranchAsync { get; init; }

		/// <summary>
		/// 高级编辑：提交完整可编辑字段快照。<paramref name="saveAsNewBranch"/> 为 <c>true</c> 时
		/// 创建新的同级分支并选中（分配新 Id），否则就地更新 <paramref name="message"/>（可改 Id，
		/// 宿主负责重映射父/子引用与消息存储）。失败时原树不变并返回明确结果，界面必须提示用户。
		/// 可选能力：为 <c>null</c> 时界面不显示“高级编辑”入口（兼容未提供该能力的旧宿主）。
		/// </summary>
		public Func<Message, MessageEditDraft, bool, Task<MessageEditResult>>? SaveAdvancedEditAsync { get; init; }

		/// <summary>从该消息继续生成（续写）。</summary>
		public required Func<Message, Task> ContinueFromAsync { get; init; }

		/// <summary>
		/// 重命名当前对话并持久化（名称会去除首尾空白）。
		/// 名称无效（为空或只含空白）时不做任何改动并返回 false，由界面提示用户。
		/// </summary>
		public required Func<string, Task<bool>> RenameAsync { get; init; }

		/// <summary>标记对话已修改并持久化。</summary>
		public required Action MarkDirty { get; init; }

		/// <summary>请求宿主重绘界面（界面在非渲染线程改动数据后调用）。</summary>
		public required Func<Task> RequestRefreshAsync { get; init; }

		/// <summary>返回 Agent 页面。导航由宿主负责，界面不直接操作路由。</summary>
		public required Func<Task> NavigateBackAsync { get; init; }

		/// <summary>
		/// 宿主请求滚动到底部（生成过程中持续触发）。
		/// 是否真的滚动由界面决定（例如用户手动上滚时应当忽略）。
		/// </summary>
		public event Action? ScrollToBottomRequested;

		/// <summary>
		/// 宿主请求把文本写入界面输入框（插件面板调用
		/// <c>ChatPanelContext.InsertIntoInputAsync</c>）。
		/// 界面在挂载时设置、卸载时清理；返回是否已处理。
		/// </summary>
		public Func<string, bool, Task<bool>>? InputInsertHandler { get; set; }

		/// <summary>由宿主调用：通知界面滚动到底部。</summary>
		public void NotifyScrollToBottom() => ScrollToBottomRequested?.Invoke();

		/// <summary>由宿主调用：请求界面把文本写入输入框（未挂载输入框时返回 false）。</summary>
		public Task<bool> RequestInputInsertAsync(string text, bool append)
			=> InputInsertHandler?.Invoke(text, append) ?? Task.FromResult(false);
	}
}
