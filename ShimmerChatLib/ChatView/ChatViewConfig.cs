using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;

namespace ShimmerChatLib.ChatView
{
	/// <summary>
	/// 对话界面配置负载的标记接口。
	/// <para>
	/// 每种可配置的对话界面在 <see cref="ChatViewAttribute.ConfigType"/> 中声明自己的配置类型，
	/// 配置以 JSON 形式随 <see cref="ChatViewProfile"/> 持久化。类型由注册表白名单决定，
	/// 反序列化时不会接受配置文件里的任意类型名。
	/// </para>
	/// </summary>
	public interface IChatViewConfig
	{
	}

	/// <summary>
	/// 没有额外选项的对话界面使用的空配置。
	/// </summary>
	public sealed class EmptyChatViewConfig : IChatViewConfig
	{
	}

	/// <summary>
	/// 对话界面配置编辑器的基类。编辑器的唯一参数契约：
	/// <see cref="Config"/> 是宿主反序列化出的强类型配置实例，
	/// <see cref="OnConfigChanged"/> 在每次修改后由编辑器调用，宿主据此更新草稿 / 保存。
	/// <para>
	/// 编辑器由 <see cref="ChatViewAttribute.EditorType"/> 声明，宿主通过
	/// <c>DynamicComponent</c> 渲染并只传入这两个参数。
	/// </para>
	/// </summary>
	public abstract class ChatViewConfigEditorBase : ComponentBase
	{
		/// <summary>宿主传入的配置实例；具体编辑器用 <see cref="TypedConfig{TConfig}"/> 取得强类型视图。</summary>
		[Parameter, EditorRequired]
		public IChatViewConfig Config { get; set; } = default!;

		/// <summary>配置改变后通知宿主。宿主保存的始终是完整配置对象。</summary>
		[Parameter]
		public EventCallback<IChatViewConfig> OnConfigChanged { get; set; }

		/// <summary>取得声明类型对应的配置实例；类型不符说明注册表或宿主传参违约，显式失败。</summary>
		protected TConfig TypedConfig<TConfig>() where TConfig : class, IChatViewConfig
		{
			if (Config is TConfig typed) return typed;
			throw new InvalidOperationException(
				$"Chat view config editor '{GetType().FullName}' expected {typeof(TConfig).FullName} " +
				$"but received {(Config == null ? "null" : Config.GetType().FullName)}.");
		}

		/// <summary>通知宿主当前配置已变化。</summary>
		protected Task NotifyConfigChangedAsync() => OnConfigChanged.InvokeAsync(Config);
	}
}
