# 对话界面配置文件系统

对话界面不再直接挂在 Agent 上，而是由**对话界面配置文件（ChatViewProfile）**承载：
用户创建 / 编辑配置文件，每个配置文件选择一个已注册的对话界面作为基底并保存该界面的选项，
Agent 只选择配置文件。插件定义的对话界面依旧通过 `IChatView` + `[ChatView]` 自动发现，
内置界面与插件界面走同一套配置契约。

## 1. 数据模型与持久化

```csharp
public sealed class ChatViewProfile
{
    public const string DefaultId = "default";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string BaseViewId { get; set; } = "";   // 基底对话界面 ChatViewAttribute.Id
    public string ConfigJson { get; set; } = "{}"; // 由基底界面的 ConfigType 决定
}
```

- 存储位置由 `ChatViewProfileStore` 统一管理（KV space `ChatViewProfiles` / key `profiles`），
  内容为配置文件数组的 JSON；读取损坏、空条目或重复 Id 会抛出 `JsonException`，由调用方显式处理。
- `Agent.ChatViewProfileId` 持久化 Agent 选择的配置文件 Id；为空使用默认配置文件。
- **默认配置文件**：Id 固定为 `default`，由 `ChatViewProfileService` 首次读取时懒创建并落盘，
  不可删除；Agent 未指定配置文件、引用不存在的配置文件、基底界面缺失或配置损坏时都会回退到它。
  默认配置文件本身可编辑名称、基底与选项。
- **不迁移旧选择**：旧的 `Agent.ChatViewId` 只为读取历史 JSON 保留，不参与解析也不迁移；
  无论旧值是什么，Agent 都使用 `ChatViewProfileId`（未设置即默认配置文件）。
  保存 Agent 时 `ShouldSerializeChatViewId()` 返回 `false`，该字段从新数据中移除。
- 新的配置文件 Id 为随机 GUID 字符串；创建后不可在界面中修改。

## 2. 对话界面声明配置类型与编辑器类型

`[ChatView]` 在原有 `Id` / `NameKey` / `DescriptionKey` / `Icon` / `Order` / `IsDefault` 之外新增：

| 属性 | 说明 |
|------|------|
| `ConfigType` | 该界面的配置负载类型：实现 `IChatViewConfig`、非抽象、有公共无参构造函数 |
| `EditorType` | 配置编辑器 Blazor 组件：继承 `ChatViewConfigEditorBase`、非抽象 |

注册表 `ChatViewRegistry` 是唯一校验处，`ChatViewInfo` 同时携带 `ConfigType` 与 `EditorType`：

- 二者成对声明且合法 → 正常注册。
- 只声明一个，或类型不满足约束 → 记录错误日志并跳过该界面。
- 二者都未声明的旧插件界面 → 兼容加载为无选项界面
  （`EmptyChatViewConfig` + `EmptyChatViewConfigEditor`），同时记录告警。

配置编辑器统一契约定义在 `ChatViewConfigEditorBase`：

- `[Parameter] IChatViewConfig Config`：宿主传入的配置实例；
- `[Parameter] EventCallback<IChatViewConfig> OnConfigChanged`：每次修改后由编辑器回传完整配置；
- `TypedConfig<TConfig>()` 取得强类型配置，类型不符显式抛出；
- `NotifyConfigChangedAsync()` 通知宿主。

宿主的配置管理页通过 `DynamicComponent` 只传这两个参数渲染编辑器，编辑器抛出的异常由
`ErrorBoundary` 捕获并展示。`ChatViewConfigCodec` 负责默认实例化、序列化与**按声明的
`ConfigType` 白名单**反序列化；配置 JSON 中的类型名不会被当作任意类型解析。

## 3. 标准对话界面选项

内置只注册一个 `standard` 对话界面；原独立注册的聚合界面已移除并合并为其选项：

```csharp
public enum StandardToolCallDisplayMode { Normal, Aggregated }

public sealed class StandardChatViewConfig : IChatViewConfig
{
    public bool ThinkingExpandedByDefault { get; set; }
    public bool ToolCallExpandedByDefault { get; set; }
    public bool ToolResultExpandedByDefault { get; set; }
    public StandardToolCallDisplayMode ToolCallDisplayMode { get; set; } = Normal;
    public bool AiBubbleEnabled { get; set; }      // 默认 false
    public bool ShowUserName { get; set; }         // 默认 false
    public bool ShowAgentName { get; set; } = true;
}
```

- `ToolCallDisplayMode = Normal`：逐条消息单独显示（是否用气泡包裹由 `AiBubbleEnabled` 控制，默认）。
- `ToolCallDisplayMode = Aggregated`：连续的 AI / 工具结果消息合并为回合（默认无气泡，可开启气泡），
  工具调用集中到可折叠的「工具调用活动」块（原聚合界面的行为）。
- `AiBubbleEnabled = false`（默认）：AI 回复直接铺在页面背景上，占满中央内容列，
  适合长文本、代码与宽表格；`true` 时恢复卡片气泡（普通与聚合模式均生效）。
- `ShowUserName = false`（默认）：用户消息上方不显示昵称，仅隐藏用户名称文本；
  助手 / 工具 / 系统标签、分支切换与消息操作仍保留。`true` 时显示用户配置的昵称。
- `ShowAgentName = true`（默认）：AI 消息与聚合回合头部显示 `Context.Agent.Name`；
  `false` 时隐藏助手名称标签，正文、思考、概览徽标、分支与整块操作仍保留。
- 表格由 `MarkdownRenderNode` 输出 `.chat-table-scroll` 横向滚动容器（原始 HTML 表格无该容器时
  由表格自身滚动）。聊天外壳给表格统一的边框、表头底色、行分割线、悬浮高亮与最小列宽
  `150px`，宽表在容器内横向滚动，不再挤压列宽。
- 三个默认展开选项取代了杂项设置中的「思考 / 工具调用 / 工具结果默认折叠」：
  默认仍全部折叠；`ToolCallExpandedByDefault` 同时让历史回合的活动块默认展开，
  进行中的回合始终展开（用户手动开合后以用户操作为准）。
- 默认配置文件首次创建时会把旧 KV 的 `App/thinking_collapsed`、
  `App/toolcall_collapsed`、`App/toolresult_collapsed` 读取一次作为这三个选项的初始值；
  之后配置完全由配置文件承载。杂项设置页不再显示或写入这三项。

### 中央内容区宽度

- 宽度是**窗口级布局偏好**，不随 `ChatViewProfile` 复制，保存在 KV
  `App/chat_content_width`（十进制整数 px，`ChatContentWidth` 为唯一常量来源）。
- 取值范围 `480–1600`，默认 `960`：消息列与输入区共用 `--chat-content-width`，
  窗口更窄时由 CSS `min(..., 100%)` 自适应，不产生横向滚动。
- 标准界面通过 `ChatViewShell` 的 `ContentWidth` / `ResizableContent` / `ContentWidthChanged`
  接入，中央区域左右两侧提供可聚焦的 `role="separator"` 手柄：
  - 手柄常态为不可见的窄命中区，不占用阅读注意力；仅当指针悬停到手柄、键盘聚焦
   或正在拖拽时显示。触屏等无悬停设备保留低透明度把手，保证宽度仍可调整；
  - 按住拖动（鼠标 / 触控笔 / 触屏，`pointer` 事件 + pointer capture）：JS 直接改 CSS 变量实时
    对称调整，松手才回调 `OnContentResizeCommitted` 并写入 KV；
  - 聚焦后方向键每次 `32px`，`Home` / `End` 到最窄 / 最宽，双击恢复默认宽度；拖动中收到
    `pointercancel` / `lostpointercapture` 时取消并恢复拖动前宽度；
  - 持久化值非法（非整数、超出范围）时 `StandardChatView` 记录 `LogWarning` 并显式回退默认宽度。
- 宽度拖拽仅显示视觉与布局变化，不改写对话数据、消息树或当前配置文件的 `ConfigJson`。

### JS 监听的挂载与释放

- `ChatViewShell` 的拖入 / 粘贴图像、滚动跟随与内容区宽度拖拽监听只在首次渲染后的
  `OnAfterRenderAsync` 中挂载，并分别记录是否挂载成功。
- `DisposeAsync` 只注销确实挂载成功的监听，之后释放 .NET 回调引用并解除对话上下文订阅；
  未执行 `OnAfterRenderAsync` 的静态预渲染实例、或挂载失败的监听不会触发 JS 互操作。
- 注销时若电路已断开或 JS 运行时已释放，清理失败会被视为无需清理；其它注销异常仍按错误记录。

## 4. 解析与显式回退

`IChatViewProfileService.ResolveForAgent(agent)` / `Resolve(profileId)` 返回 `ResolvedChatView`：

| 情形 | `Issue` | 实际使用 |
|------|---------|----------|
| 一切正常（或 Agent 用默认） | `None` | 对应配置文件 + 基底界面 + 强类型配置 |
| Agent 引用的配置文件不存在 | `ProfileMissing` | 默认配置文件，告警条提示原 Id |
| 配置文件存储 JSON 损坏 | `ProfileStoreInvalid` | 内存中的默认配置文件（不覆盖损坏存储），告警条提示错误 |
| 配置文件基底界面未注册 | `BaseViewMissing` | 默认配置文件；默认配置文件自身基底缺失时退到注册表默认界面 + 其默认配置 |
| 配置 JSON 无法反序列化 | `ConfigInvalid` | 非默认配置文件回退到默认配置文件；默认配置文件使用该界面的新默认配置 |

每次回退都会记录日志（非法 / 回退多为 `LogWarning`，存储损坏为 `LogError`），
`AgentChatPage` 把 `Issue` 映射为顶部警告条；`ChatViewContext` 始终携带最终生效的
`Profile` 与 `Config`，界面通过 `Context.GetConfig<TConfig>()` 使用配置。

## 5. 界面入口

- **对话界面配置页** `/chatviews`（导航「表示 > 对话界面配置」）：
  基于 `ConfigShell` 创建 / 克隆 / 重命名 / 删除 / 保存配置文件；可编辑名称、选择基底界面，
  切换基底会重置为该界面的默认配置并提示保存。基底选择下方由该界面声明的编辑器渲染选项。
  默认配置文件隐藏删除按钮；服务层同样拒绝删除。
- **Agent 设置页**：选择配置文件（展示名称、基底界面与描述，并提供管理入口）；
  引用未注册配置文件时在选项中明确提示实际使用默认配置文件。
- **杂项设置页**：已移除显示设置的三个折叠开关，只保留其余设置。
- **Creator 工具**：`creator_agent` 的 `update` / `get` / `list` 使用
  `chat_view_profile_id`；`list_chat_view_profiles` 列出配置文件，
  `list_chat_views` 列出可作为基底的界面（含 `config_type` / `editor_type`）。

## 6. 测试

- `ShimmerChat.Tests/ChatViewRegistryContractTests.cs`：内置界面只含 `standard`，
  校验 `Context` 参数、配置类型与编辑器类型合法、配置编解码成功与失败路径、本地化 Key。
- `ShimmerChat.Tests/ChatViewProfileServiceTests.cs`：默认配置文件懒创建与旧显示选项一次性读取、
  旧 `ChatViewId` 不迁移且不写回、配置 CRUD 与强类型解析、缺失配置文件 / 基底 / 配置 / 存储损坏的显式回退。
- `ShimmerChat.Tests/ChatViewRenderTests.cs`：普通 / 聚合工具调用选项、AI 气泡、用户名与 Agent 名
  默认外观及开关、表格滚动与分割线样式、宽度手柄无障碍属性与默认隐藏、持久宽度恢复与非法值回退、
  静态预渲染释放时不调用 JS 互操作且不记录清理失败。
- `ShimmerChat.Tests/ChatContentWidthInteractionTests.cs`：bUnit 键盘微调、JS 拖拽落点持久化、
  双击复位与越界回调拒绝、交互实例释放时已挂载的 JS 监听只注销一次。
- `ShimmerChatLib.Tests/ChatContentWidthTests.cs`：宽度解析边界与显式失败。
- `ShimmerChatBuiltin.Tests/ChatView/ChatTurnGroupingTests.cs`：聚合工具调用模式的分组逻辑。
- `ShimmerChatBuiltin.Tests/Render/MarkdownRenderNodeTests.cs`：表格滚动容器包裹、列对齐保留、
  原始 HTML 表格不重复包裹。
