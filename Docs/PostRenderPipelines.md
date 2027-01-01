# Post-Generation & Render Modifier 管线

ShimmerChat 2.0 新增两个后处理管线，分别在 LLM 响应后和消息渲染时执行。

---

## Post-Generation 管线

在 LLM 生成响应后执行。它不只是"改一段文本"——后处理树就是**回合控制器**：
节点可以改写本轮响应、直接增删改对话消息（并落库），并决定是否继续下一轮。

### IPostGenerationNode

```csharp
public interface IPostGenerationNode
{
    Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context);
}
```

> 树结构状态由 `PostGenerationNodeWrapper` 持有；执行失败时包装器补齐 `NodeId`/`NodeName`。
> 包装器旁路（`IsBypassed`）：开启后该节点及整棵子树执行时被跳过并返回成功，`LoopDirective` 等副作用都不会产生；
> 旁路整个后处理树时，响应原样提交、循环按默认 `Stop` 结束。

### PostNodeExecutionContext

```csharp
public class PostNodeExecutionContext
{
    public PostGenerationEnv Env { get; }
    public CancellationToken CancellationToken { get; }
}
```

### PostGenerationEnv

```csharp
public class PostGenerationEnv
{
    // 本轮输出（权威来源：提交阶段会用它覆盖 CurrentMessage 的完整消息内容）
    public string ResponseText { get; set; }
    public ChatMessage ResponseMessage { get; private set; }
    public void SetResponse(ChatMessage message);              // 整体替换响应（含 toolCalls / thinking）

    // 回合上下文
    public int RoundIndex { get; }                             // 0-based，副作用节点可据此只在首轮执行
    public Message? CurrentMessage { get; }                    // 本轮 assistant 的 Message 活对象
    public IReadOnlyList<IToolV2> Tools { get; }               // 本轮可用工具

    // 直接操作对话
    public Chat Chat { get; }                                  // = Persistent.Chat
    public IMessageStoreService? MessageStore { get; }         // null = 虚拟会话，不落库

    // 循环控制
    public PostLoopDirective LoopDirective { get; set; }       // 默认 Stop
    public bool ToolCallsHandled { get; set; }
    public bool ChatMutated { get; set; }

    public IReadOnlyList<ContextSegment> PreFragments { get; }
    public Dictionary<string, object> SharedState { get; }     // 跨轮复用
    public PersistentEnv Persistent { get; }
    public ITreeNodeSerializer Serializer { get; set; }
}
```

**节点直接操作对话**，没有中间提交通道：

```csharp
var env = context.Env;
var msg = new Message
{
    message = new ChatMessage { Content = "text" },
    sender = Sender.User,
    timestamp = DateTime.Now
};
env.Chat.AddMessage(msg);
if (env.MessageStore is { } store)
    env.Chat.SaveMessage(store, msg);
env.ChatMutated = true;
```

`PostChat` 是同一件事的薄封装（负责落库与顺序号），可以绕过：

```csharp
PostChat.Append(env, new ChatMessage { Content = "text" }, Sender.User);
PostChat.InsertAfter(env, anchor, new ChatMessage { Content = "x" }, Sender.AI);
PostChat.Replace(env, target, new ChatMessage { Content = "y" });
PostChat.Remove(env, target);
```

### 循环控制

整棵树执行完毕后，宿主按 `LoopDirective` 决定是否再生成一轮：

| 指令 | 行为 |
|------|------|
| `Stop`（默认） | 本轮结束，生成完成 |
| `Continue` | 重建前生成环境（读取最新的 Chat.Messages）后再次请求模型 |

**工具调用不会被自动执行。** 它由 `PostToolCallNode` 完成——后处理树里没有这个节点，
本轮的工具调用就不会被执行，宿主会记录告警并强制结束循环（继续循环只会重复拿到同样的调用）。

安全网：`ResponseMessage.toolCalls` 非空且 `ToolCallsHandled == false` → `LogWarning` + `DebugOutput` + 强制 Stop。

### 工具接口与取消

`PostToolCallNode` 按 `IToolV3` → `IToolV2` 分派：

- `IToolV3` 收到 `ToolInvocationContext`（tool_call id / 工具名 / 原始参数 JSON / 轮次）与本轮取消令牌，
  返回结构化 `ToolResult`；`ToolResult.Images` 会写到 tool_result 消息的 `Message.Images`。
- 旧 `IToolV2` 只收参数 JSON，返回值被包装成 `ToolResult.Ok`，行为与迁移前一致（但无法响应取消）。
- 预期失败（`ToolResult.Fail`）在 `continueOnToolError=true` 时写成 `[Tool error] CODE: message` 给模型，
  否则节点返回带错误码的 `NodeResult.Failure`；两条路径都会写 DebugOutput。
- 工具抛出的异常在 `continueOnToolError=true` 时同样变成 `[Tool error]` 文本并留痕。

**取消契约**：`ct` 真取消时工具抛出的 `OperationCanceledException` 会穿过执行节点、后处理管理器与轮次循环，
由生成会话按“用户停止”收尾——不会写成工具错误，也不会提交半轮结果；`ct` 未取消却抛出的
`OperationCanceledException` 视为工具内部超时，按失败处理。等待用户输入（如 `ask_user`）发生在
`IToolV3.ExecuteAsync` 内部，用户停止时随 `ct` 一起中断。

### 内置节点

| 节点 | 职责 |
|------|------|
| `PostSequenceNode` | 顺序执行子节点（支持 Repeat） |
| `PostCallNode` | 引用 `PostGenerationPreset` 并内联执行 |
| `PostToolCallNode` | **执行本轮工具调用**，结果写入对话并置 `Continue` |
| `PostLoopDirectiveNode` | 显式设置循环指令 |
| `PostMessageNode` | 追加消息，或覆盖本轮响应文本 |
| `PostCSharpScriptNode` | 直接执行可信 C# 脚本，可改写响应、操作对话并设置循环指令（见 [CSharpScriptNodes.md](CSharpScriptNodes.md)） |
| `PostIfNode` | 按响应文本 / 工具名 / 共享状态 / KV 条件分支，支持数值相等、包含与大于/小于比较 |
| `PostFallbackExecuteNode` | 按顺序尝试后处理回退列表，返回第一个成功结果；全部失败则本轮失败 |
| `PostContextLengthFromUsageNode` | 从本轮生成元信息读取总上下文长度（目前支持 OpenAI Chat Completion `usage.total_tokens`）并写入 SharedState |
| `PostContextLengthFromTokenizerNode` | 用配置的 Tokenizer 统计上下文片段与本轮响应的 token 总数并写入 SharedState |
| `PostSubAgentNode` | 用子智能体处理响应文本（内部跑独立的轮次循环） |
| `PostDebugOutputNode` | 将 LLM 响应写入调试输出 |
| `AutoChatNameNode` | 根据对话内容自动命名会话 |
| `RequestCompactNode` | 追加可选 Role 的提示消息并继续下一轮，把下一轮 assistant 回复捕获为 compact 锚点（见 [Compact 系统](使用方法/CompactSystem.md)） |

默认预设 `__default__` 为：`PostDebugOutputNode` → `AutoChatNameNode` → `PostToolCallNode`。

### 请求 compact（RequestCompactNode）

`RequestCompactNode` 是 compact 系统在 Post 管线的产生者：

1. 没有待处理请求时，追加一条可选 Role（默认 `user`）的提示消息，要求模型输出交接摘要，并设置 `LoopDirective = Continue`；
2. 下一轮 assistant 响应到达后，把响应正文写入该响应消息的 `Metadata["compact"]`，以该消息为新的 compact 锚点；
   默认移除临时提示消息（`RemovePromptMessage`）；
3. 用户可见的提示消息角色、提示词与是否移除提示消息都可配置。

待处理状态保存在提示消息的持久化 `Metadata["compact_request"]` 中，生成中断后仍可识别。
注意该节点每次执行且没有待处理请求时都会发起一次压缩请求，需要按条件触发时请放进 `PostIfNode` 分支。
完整语义、存储格式与排查见 [Compact 系统](使用方法/CompactSystem.md)。

### 上下文长度与回退（PostContextLength / PostFallbackExecute）

`PostContextLengthFromUsageNode` 和 `PostContextLengthFromTokenizerNode` 都把本轮总上下文长度
按整型 token 数写入指定的 `PostGenerationEnv.SharedState` 键（SharedState 与 Pre 管线、跨轮次共用）：

- Usage 节点只识别 OpenAI Chat Completion 的 `usage.total_tokens`；生成元信息缺失、找不到
  `usage`/`total_tokens` 或字段格式非法都会显式失败，不会因此写入 SharedState。
- Tokenizer 节点读取「Tokenizer 配置」面板保存的多配置列表（`Tokenize/profiles` 与 `Tokenize/active`），
  统计 `PreFragments` 的正文/thinking/工具调用文本与本轮响应文本之和。节点的 `TokenizerProfileId`
  留空时跟随当前激活配置，指定后固定使用该配置；指定不存在的配置不会回退到当前配置。
  旧版单路径 `Tokenize/local_vocab_path` 会在首次读取时迁移为 id 为 `default` 的配置并设为当前，
  因此旧预设无需修改即可继续运行。没有任何配置、配置存储损坏、所选配置路径为空、文件缺失、
  加载或编码失败都显式失败。结果不包含角色标记、工具定义和图像等协议开销，属于本地估算。
- 两个节点都要求 SharedState 键非空，失败路径不覆盖已有键值。

`PostFallbackExecuteNode` 与 Pre 管线的 `FallbackExecuteNode` 语义一致：按顺序执行回退列表，
返回第一个成功结果，避免被错误的长度来源阻断本轮；全部失败时返回 `COMMON_ERROR`，详情中带上
各分支的错误码与消息。**失败分支的副作用不会回滚**，因此适合把只读探测或“成功后才写状态”的节点
放进回退列表。可把 Usage 节点放在前面、Tokenizer 节点放在后面，组合成不依赖 provider usage 的
长度采集。Compact 的完整触发示例见 [Compact 系统](使用方法/CompactSystem.md#按上下文长度自动触发-compact后生成)。

### 消息树契约

会话不再有全局 `Order` 或独立的 Version 对象。每个 `Message` 是树节点，自身保存完整状态
（内容、工具调用、图片附件、Metadata、生成状态）；`Message.Children` 是同一父节点下
“下一条消息”的有序分支，`Message.ActiveChildId` 保存当前选中的分支。`Chat.RootMessageIds`
与 `Chat.ActiveRootMessageId` 保存根分支（问候语即根分支）。`Chat.Messages` 是由根沿
`ActiveChildId` 派生的**活动路径**，不是整棵树；`Chat.AllMessages` 才包含隐藏分支。

- `Chat.AddMessage` 把节点追加为当前活动叶子的子节点；`Chat.AddBranch` 为指定节点创建同级分支，
  旧节点及其子树保持不变。
- `Chat.SelectBranch` 只修改父节点（或根）的选中分支，随后重建活动路径。
- `Chat.AddEditedBranch` 以原节点为模板创建应用编辑内容的新同级分支并选中（“保存为新分支”）；
  原节点及其子树保持不变，新分支是叶子节点，持久化失败时回滚内存树修改。
- `Chat.ApplyMessageEdit` 就地应用高级编辑草稿（含图像、ToolCalls、Metadata 等）；修改 `Id` 时
  同步重映射父/子/根引用与消息存储记录，失败时回滚内存与已写入的存储。
- `Chat.InsertMessageAtActiveIndex` / `Chat.InsertMessage` 在活动路径中间插入消息时，会把该位置
  后续的分支组整体挂到新消息下，保持树的链式顺序。
- `Chat.DeleteMessage` 移除节点并把其子节点按顺序提升到父节点（保留后续消息）；`Chat.DeleteSubtree`
  删除节点及全部后代（Shift+删除）。
- 消息存储按节点 Id 存取，不排序；文件与 LiteDB 实现都必须完整保存树字段。父节点的
  `Children`/`ActiveChildId` 更新属于结构变更，调用方必须通过 `Chat` API 落库。
- 节点若绕过 `Chat` API 直接改 `ObservableCollection`，回合末的 `Chat.ValidateTree()` 会告警，
  不自动修复；`Chat.LoadAllMessages` 对缺失根/选中分支的旧数据只做带日志的显式恢复。
- 旧扁平数据在 `Chat.LoadAllMessages` / `Chat.LoadAndMigrate` 时懒迁移：旧 Message 的多个
  Version 拆成同级节点，当前版本继承旧节点 Id 与后续链，旧 Order 用于还原父子链与兄弟顺序。

### 集成点

`GenerationManagerV2.MainLoopHost.OnAssistantCompleteAsync()` 每轮：

1. 执行后处理树 → `PostPipelineResult`（取消时 `OperationCanceledException` 直接上抛，不转成失败结果）
2. 用 `ResponseMessage` 回写本轮消息，并提交节点追加的消息
3. 树结构校验 + 节点总数与存储一致性校验（只告警，不自动修复）
4. 按 `LoopDirective` 决定重建环境并继续，或结束

### 预设

存储在 KVData `"PostGenerationManager"` / `"post_generation_presets"`，类型为 `PostGenerationPreset`。

> **行为约束**：工具调用由后处理树中的 `PostToolCallNode` 执行。若 Agent 自定义了后处理树且其中没有工具节点，
> 工具调用不会执行（宿主会告警并停止循环）；默认预设已包含该节点。


---

## Render Modifier 管线

在消息渲染时执行，将原始文本通过 Markdown 渲染、正则替换、样式注入等步骤转换为最终 HTML。

### IRenderModifierNode

```csharp
public interface IRenderModifierNode
{
    void Execute(RenderNodeExecutionContext context);
}
```

注意：`IRenderModifierNode.Execute` 是**同步 void 方法**，与前两个管线的 `async Task<NodeResult>` 模式不同。失败时通过抛出 `RenderNodeException` 来报告错误。

包装器旁路（`IsBypassed`）在 `RenderModifierNodeWrapper.Execute` 入口短路：被旁路的节点不改写内容、不产生 `ChangeLog` 记录，也不抛异常——下游节点读到的是上一个未旁路节点的输出。旁路整个渲染树时内容原样通过。

### RenderNodeExecutionContext

```csharp
public class RenderNodeExecutionContext
{
    public RenderEnv Env { get; }
    public RenderPosition Position { get; init; }   // 本次渲染的位置：Body / Thinking
}
```

`Position` 由调用方（`IMessageDisplayService` / 对话界面）指定。节点据此区分同一段文本的显示区域，
例如只对正文执行 Markdown 渲染，思维链保持原样。默认值为 `Body`，旧的调用方无需改动。

### 渲染位置（RenderPosition）

| 值 | 含义 |
|----|------|
| `Body` | 消息正文（聊天气泡正文、工具结果、子智能体会话正文） |
| `Thinking` | 思维链（`ChatMessage.thinking` / reasoning） |

渲染位置只影响显示，不写入对话数据。内置对话界面在正文与思维链分别传 `Body` / `Thinking`；
自定义对话界面调用 `IMessageDisplayService.Render(..., position)` 时应显式传入实际位置，
不传则按 `Body` 处理。

### RenderEnv — 渲染管线环境

```csharp
public class RenderEnv
{
    public string GetContent();                          // 获取当前内容
    public void UpdateContent(string newContent,         // 更新内容，自动记录变更
        string nodeName, string nodeType);

    public List<RenderChangeRecord> ChangeLog { get; }   // 完整变更记录
    public ITreeNodeSerializer Serializer { get; }       // 序列化器
    public IKVDataService KVData { get; }                // KV 存储
    public ILocService? Loc { get; }                     // 本地化（宿主未提供时为 null，节点需自带回退文案）
    public Chat? Chat { get; }
    public Agent? Agent { get; }
}
```

**关键设计**：节点必须通过 `GetContent()` / `UpdateContent()` 读写内容。`UpdateContent` 自动将变更（节点名、类型、改前、改后）追加到 `ChangeLog`，确保不会遗漏记录。

### RenderNodeException — 错误处理

失败时节点抛出 `RenderNodeException`（而非返回结果对象）。管线层会捕获该异常并提取 `Code`、`NodeId`、`NodeName` 用于错误展示。

```csharp
public class RenderNodeException : Exception
{
    public string Code { get; }
    public string? NodeId { get; }
    public string? NodeName { get; }
}
```

### 内置节点

| 节点 | 职责 |
|------|------|
| `RenderSequenceNode` | 顺序执行子节点，各子节点通过 `GetContent`/`UpdateContent` 读写内容 |
| `RenderIfNode` | 按 `RenderNodeExecutionContext.Position` 分支：命中执行 `Then`，否则执行 `Else`（可留空） |
| `MarkdownRenderNode` | Markdown → HTML 渲染（基于 Markdig，可配置 PipeTables、数学公式与最大嵌套深度） |
| `RawTextRenderNode` | 原始纯文本渲染：只做 HTML 转义，不解析 Markdown / HTML，用于思维链等未经标记渲染的模型原文 |
| `HtmlSanitizeNode` | 清理消息 HTML（脚本、事件处理器、危险标签与 URL），隔离内嵌 CSS 作用域，保护代码输出；**必须排在 Markdown 之后、SVG 直出 / 代码高亮 / 代码块工具条之前** |
| `CodeHighlightNode` | 给围栏代码块加语法高亮，**必须排在 Markdown 渲染之后**；可配置跳过着色的语言（默认 `svg,mermaid`）与最大块长度 |
| `CodeBlockActionsNode` | 给代码块加语言标签与复制 / 下载按钮（行为在 `wwwroot/js/code-block-actions.js`，事件委托）；可配置跳过的语言（默认 `svg,mermaid`，与高亮节点共用默认值）；与高亮节点先后顺序无关 |
| `SvgRenderNode` | 把代码块中的 SVG（含根节点为 `<svg>` 的 XML）替换为渲染后的图片卡片，可选复制 / 下载；**必须排在 Markdown 之后、代码高亮 / 代码块工具条之前** |
| `RegexReplaceNode` | 正则表达式替换（IgnoreCase/Multiline/Singleline） |
| `RenderCallNode` | 引用 `RenderModifierPreset`，通过 `context.Env.Serializer` + `KVData` 加载 |

默认预设为 `RenderSequenceNode → [RenderIfNode(Position = Body, Then = MarkdownRenderNode, Else = RawTextRenderNode), HtmlSanitizeNode]`：
只有消息正文做 Markdown 渲染；思维链等位置不做 Markdown，而是先由 `RawTextRenderNode` 按原始纯文本做 HTML 转义，
再经过 `HtmlSanitizeNode`。**`HtmlSanitizeNode` 的输入必须是 HTML**——模型原文里的 `<T: Ord>`、`a < b` 等片段
如果未经转义直接交给它，会被 AngleSharp 当作标签；不允许的标签被 Ganss.Xss 连同全部子节点移除，未闭合的
“标签”会把后面整段文本都当成子节点吞掉。需要恢复旧的「所有位置都 Markdown」行为时，
把 `RenderIfNode` 的 `Then` 直接换成 `MarkdownRenderNode`（或把 `MarkdownRenderNode` 提到 `RenderIfNode` 之前）。

### 原始纯文本渲染（RawTextRenderNode）

`RawTextRenderNode` 用 `WebUtility.HtmlEncode` 把 `&`、`<`、`>`、引号等转成 HTML 实体，内容按字面原样显示：
不解析 Markdown、不识别 HTML 标签，也不改变空白与换行字符本身（换行如何呈现由界面 CSS 决定）。
输出本身已是安全的 HTML 文本，可继续经过 `HtmlSanitizeNode` 而不会丢失内容；没有需要转义的字符时
不调用 `UpdateContent`，不记录变更。默认预设把它放在 `RenderIfNode` 的 `Else` 分支，覆盖 `Thinking` 等非正文位置。
若自定义树要在 `Thinking` 上渲染 Markdown 或受信任的 HTML，可自行替换该分支，但产出 HTML 后仍应经过 `HtmlSanitizeNode`。

「跳过语言」的语义在两处一致：`CodeHighlightNode.SkipLanguages` 与 `CodeBlockActionsNode.SkipLanguages`
都按 `<code>` 的 `language-xxx` / `lang-xxx` 识别（逗号、分号或空白分隔，大小写不敏感），默认值由
`CodeBlockHtmlScanner.DefaultSkipLanguages` 单点定义。命中的代码块既不着色也不加工具条，整块原样保留给
下游直出节点（SVG / Mermaid 等）；清空该配置即可恢复处理这些块。

### HTML 安全清理与 CSS 隔离（HtmlSanitizeNode）

`HtmlSanitizeNode` 在渲染管线里清理模型产出的 HTML（基于 HtmlSanitizer + AngleSharp）。它只处理 HTML：
纯文本来源（如默认预设里的思维链）必须先经 `RawTextRenderNode` 转义，否则代码里的尖括号会被当成标签解析：

- **JS 清理**：移除 `<script>`、`<iframe>`、`<object>`、`<embed>`、`<link>`、`<meta>`、`<base>`、`<template>` 等
  危险或会加载外部文档的标签；移除所有 `on*` 事件处理器、`srcdoc` 等属性；`href` / `src` 等 URL 属性按协议白名单过滤，
  `javascript:`、`vbscript:`、`data:text/html`、`data:image/svg+xml` 等一律拒绝；内嵌 SVG 只放行绘制所需的子集
  （不含 `foreignObject` / `use` / 动画元素），事件与脚本仍会被移除。
- **CSS 隔离**：允许的 `<style>` 规则会被解析并重写——每条选择器加上本消息独有的
  `[data-html-scope="<hash>"]` 前缀，`@keyframes` 名称改成 `hs-<hash>-kN` 并同步改写 `animation` / `animation-name`
  引用（含内联 `style` 属性），`@media` / `@supports` / `@container` / `@layer` 递归处理且命名 layer 加作用域前缀。
  `@import`、`@font-face`、`@page`、`@property`、命名 `@layer` 语句等会影响全局环境或加载外部资源的规则被丢弃。
  `style` 属性由白名单属性与危险值过滤（`expression()`、`behavior`、`-moz-binding`、危险 `url(...)` 等会被移除），
  输出包在 `<div class="html-sanitize-scope" data-html-scope="...">` 容器里，并用带 `!important` 的
  `position: relative; isolation: isolate; contain: layout style;` 把定位与层叠限制在消息内。
- **内容清理**：按白名单保留常见排版标签、表格、`details` / `summary`、MathML 公式（含 `annotation`）以及
  KStyleMath `KatexHtml` 使用的内联 SVG 绘制子集；`class`、`aria-*`、`data-html-scope` 等必要属性放行。
- **代码输出保护**：在清理前按标签级扫描保护 `<pre>` / `<code>` 区域；内容只包含安全代码标签
  （`pre` / `code` / `span` / `br` / `wbr`，属性仅 `class`）时整段原样保留，Markdig 的实体编码、缩进空白、
  语法高亮 `hljs-*` span 都不会被重新序列化。代码块里展示的 `&lt;script&gt;`、`<style>` 等示例文本因此不会误删；
  若代码标签内混入了真实的活动元素（如未转义的 `<script>`），该区域会改走正常清理而不是原样恢复。

节点属性：

| 属性 | 默认 | 行为 |
|------|------|------|
| `AllowStyleTags` | `true` | 保留并隔离 `<style>`；关闭时移除所有 `<style>` 标签且不包作用域容器 |
| `AllowInlineStyles` | `true` | 保留并清理 `style` 属性；关闭时移除所有 `style` 属性 |
| `AllowDataImages` | `true` | 只放行 png / jpeg / gif / webp / bmp / avif 的 base64 `data:` 图片；关闭时拒绝所有 `data:` URL |

清理后的输出是幂等的：同一份 HTML 再次经过节点时复用已有作用域 id，输出保持一致。
为了不破坏代码块，**`HtmlSanitizeNode` 必须排在 `MarkdownRenderNode` 之后，且排在 `SvgRenderNode` /
`CodeHighlightNode` / `CodeBlockActionsNode` 之前**——后三者产出的复制 / 下载按钮、SVG 模板与高亮 span
不应再经过 HTML 重序列化。

### SVG 直出（SvgRenderNode）

`SvgRenderNode` 扫描 Markdown 渲染后的 `<pre><code>` 块，**按内容而不是按语言**识别 SVG：

- 代码块内容必须是合法 XML，且根节点为 `<svg>`；没有 `xmlns` 的裸 `<svg>` 会被补上 SVG 默认命名空间。
- 根节点是其他元素、命中其他命名空间、XML 非法或带 DTD / 外部实体的内容都保持原代码块不变。
- 命中后整个 `<pre>` 被替换为 `<figure class="svg-render">`，只保留渲染结果与源码模板。

安全模型：SVG 以 `data:image/svg+xml;base64,...` 交给 `<img>`，不内联进 HTML。浏览器在 image 模式下不执行 SVG 脚本，
模型输出因此不会成为 XSS 载体。复制读取 `template.svg-render-source` 里的原始源码；下载从 data URL 解码规范化后的
SVG（补齐 `xmlns`、编码声明为 UTF-8），保证文件可独立打开。两个按钮可分别关闭，`MaxSvgChars`（默认 200000，0 = 不限制）
用于跳过超大代码块。按钮行为由 `wwwroot/js/svg-render.js` 事件委托处理。

排序要求：必须在 `MarkdownRenderNode` 之后，否则没有 `<pre><code>`；必须在 `CodeHighlightNode` /
`CodeBlockActionsNode` 之前，否则高亮 span 或工具条会破坏待解析的 XML 文本。

### 数学公式（KStyleMath）

`MarkdownRenderNode` 的公式渲染由 [KStyleMath](https://github.com/Kas1o/KStyleMath)（KaTeX 0.19.1 的纯 C# 移植，
仓库内以 git 子模块引入）承担，无 JS 运行时、无浏览器依赖：

| 属性 | 行为 |
|------|------|
| `EnableMath`（默认开） | 识别 `$...$`、`$$...$$`、`\(...\)`、`\[...\]` 并渲染为公式 |
| `MathOutput` | `MathML`（默认）：只输出 MathML，浏览器原生渲染，不需要额外样式；`KatexHtml`：输出与 `katex.renderToString` 一致的 HTML + MathML，需要 `katex.min.css` |

实现要点：

- 公式在 **Markdig 内联解析阶段**替换为 `HtmlInline`，因此 Markdown 不会破坏 LaTeX 里的 `_`、`*`、`\\` 等字符；
  公式节点无需与 Markdown 节点排序配合，单节点即可完成。
- 代码块与代码段由 Markdig 自己的解析器先行接管，其中的 `$` 不参与公式解析；`\$` 由转义解析器处理。
- 行内公式沿用 KaTeX auto-render 的约定：定界符内侧不能是空白，避免把 “$5 and $10” 这类金额当成公式；
  定界符未闭合时整段原样保留（流式输出中途不会出现半截公式）。
- 解析失败按 KaTeX 的约定产出 `katex-error` 标记（红字 + `title` 里的错误详情），不做静默降级。
- 渲染结果按（形态, 行内/块级, LaTeX）缓存，避免消息重渲染时重复解析。

`KatexHtml` 形态的样式：`katex.min.css` 与字体已在 `ShimmerChat/wwwroot/katex/` 下，
在主题的 `CustomCss` 里写一行即可启用（`ThemeCss` 会把自定义 CSS 放进独立的 `<style>`，`@import` 因此生效）：

```css
@import url("/katex/katex.min.css");
```

### 大表格与渲染结果缓存

Markdown 渲染使用 Markdig 1.6.x。旧版（0.41）的管道表格解析器会为每个单元格建立嵌套结构，
几千行的表格就会触发 Markdig 的 AST 深度限制并抛出
`Markdown elements in the input are too deeply nested`。升级到 1.x 后，普通大表格已可正常渲染，
但仍有两层限制需要区分：

| 限制 | 是否可配置 | 行为 |
|------|------------|------|
| `MarkdownRenderNode.MaximumNestingDepth` | 是，默认 `128`，必须大于 `0` | 透传给 `MarkdownPipelineBuilder.MaximumNestingDepth`，限制解析与渲染阶段 AST 的嵌套深度。用于合法但很深的引用、列表等；调大会增加解析开销与渲染栈占用。非正数在节点执行时显式抛出 `RenderNodeException`（`PARAM_ERROR`），不会静默使用默认值。该值是管线缓存 key 的一部分，修改后不会复用旧管线。 |
| Markdig 内部 `LargeDepthLimit = 10240` | 否，写死在 Markdig 中 | 与 `MaximumNestingDepth` 无关。用于限制超长行内分隔符链等病态输入；Markdig 1.6–1.8 中大量带格式单元格的管道表格仍会触发它。 |

大表格的剩余问题与 `PipeTableDepthGuardExtension`：Markdig 1.x 虽然把表格的单元格改成了扁平结构，
但整张表格仍作为同一个段落的行内流解析，`**` / `*` 等强调分隔符在后处理前会一层层嵌套。
每个单元格都带格式时（例如 1000 行 × 10 列的 `**value**`），解析期就会累积上万个开放容器并撞上
`LargeDepthLimit`，抛出同一条异常——即使把 `MaximumNestingDepth` 调大也无效（上游 1.8.0 仍可复现）。
`PipeTableDepthGuardExtension` 在嵌套深度达到 `1024` 时让表格边界（`|` 与换行）直接挂回根节点，
由后续的单元格拆分与强调后处理继续处理；普通大小文档的输出与原解析器一致。没有改用
`PipeTableOptions.UseGfmRules` 的块级 GFM 解析器，因为它会把行内代码中未转义的 `|` 当作列分隔符，
改变现有宽松管道表格的渲染结果。升级 Markdig 前应先复核该扩展是否仍有必要、是否仍与新的解析器实现兼容。

开启 PipeTables 时，`MarkdownRenderNode` 通过
`TableScrollMarkdownExtension` 将 Markdown 表格包进 `.chat-table-scroll` 容器，
聊天外壳让宽表在容器内横向滚动并保留表格的原生列宽分配；
直接写入 HTML 的原始 `<table>` 不会被二次包裹，由 `.chat-msg-body table` 的样式兜底滚动。

渲染结果的复用**不在节点树之外做**，而是由 `RenderSequenceNode` 显式承担：

| 属性 | 默认 | 行为 |
|------|------|------|
| `CacheOutput` | `false` | 命中时跳过 children，直接复用上次的 HTML |
| `CacheErrors` | `false` | 显式开启后缓存 `RenderNodeException` 的 code / message / 节点信息，命中时直接重抛 |

- 缓存 key = 节点 Id + 输入内容 + 当前语言 + `RenderEnv.TreeRevision` + `RenderNodeExecutionContext.Position`。
  `TreeRevision` 由根树修订号与 `PipelinePresetStore` 的写入版本组成，
  Agent / Chat 树或预设被编辑后自动失效，不需要序列化整棵子树。
  位置进入 key，避免同一段文本在正文与思维链之间复用错误的渲染结果。
- **只应对确定性渲染开启**。缓存节点不会检查子树是否纯；插件节点如果读外部状态
  （文件、网络、时间、KVData），必须放在缓存区域之外。
- 流式生成期间 `AllowCacheWrites` 为 false：内容每个增量都会变化，
  写入只会产生一次性 key 并污染缓存池，因此只读不写。
- 池子按总字符数（32M）+ 单条上限（4M）+ 条目数（512）做 LRU 淘汰，
  不做“满就清空”，避免所有热点同时失效。超大输出直接不缓存。
- **默认预设不开启缓存**；需要时由用户或预设作者把一段 Sequence 的 `CacheOutput` 打开。
- 渲染预设必须经 `PipelinePresetStore.WriteAll` 写入（它会递增版本号）。绕过它直接写 KVData
  不会刷新 `TreeRevision`，`CacheOutput` 会继续命中旧结果。

`RenderCallNode` 与 `RenderModifierManager` 还会缓存**反序列化后的树**：
同一份 JSON 只构建一次节点树，预设 / Agent / Chat 树内容变化后换 key。
这会跨渲染复用节点实例，因此渲染节点只能把字段当配置使用，不得保存执行期状态。

新增自定义对话界面直接调用 `IMessageDisplayService.Render` 时，
应把 `allowCacheWrites: !message.IsStreaming` 传下去；渲染树里的
`RenderSequenceNode.CacheOutput` 负责实际复用。见
[插件开发](PluginDevelopment.md#对话界面ichatview)。

### 执行示例

```csharp
[NodeInfo("node.my_render", Icon = "⬇", Color = "var(--node-tool)",
    CategoryKeys = ["category.render"])]
public class MyRenderNode : IRenderModifierNode
{
    public void Execute(RenderNodeExecutionContext context)
    {
        var content = context.Env.GetContent();
        var result = DoSomething(content);
        context.Env.UpdateContent(result,
            context.CurrentNodeName ?? GetType().Name, GetType().Name);
    }
}
```

> `IRenderModifierNode` 不再继承 `ITreeNode`。显示名从执行上下文的 `CurrentNodeName` 读取
> （由 `RenderModifierNodeWrapper` 在执行期间设置），不要写死在节点类里。

### 集成点

`MessageDisplayServiceV1.RenderWithDetails()` 调用
`IRenderModifierManager.RenderWithLog(agent, content, chat, allowCacheWrites, position)`，
返回 `(string Content, List<RenderChangeRecord> ChangeLog)` 元组。`allowCacheWrites` 由调用方按消息是否流式传入，
`position` 表示渲染位置，两者最终落到 `RenderEnv.AllowCacheWrites` 与 `RenderNodeExecutionContext.Position`。

- **成功**：直接使用 `Content` 作为 HTML
- **失败**：调用 `BuildErrorHtml()`（私有方法）输出完整 `ChangeLog` + 错误信息

不再有 fallback 到旧 Markdig 管线的逻辑——有问题直接带完整记录报错。

### 预设

存储在 KVData `"RenderModifierManager"` / `"render_modifier_presets"`，类型为 `RenderModifierPreset`。

---

## 自定义节点开发

两种管线的新节点开发流程与 Pre-Generation 相同：

1. 实现 `IPostGenerationNode` 或 `IRenderModifierNode`
2. 标记 `[NodeInfo]` + 属性标记 `[NodeProperty]`
3. 节点自动出现在对应管线的编辑器菜单中

详见 [节点编辑器系统](NodeEditorSystem.md)。

---

## 与旧系统的关系

Render Modifier 管线取代了旧的 `IMessageRenderModifier` 系统（该接口已标记 `[Obsolete]`）：
旧 `RegexRenderModifier` 的能力由 `RegexReplaceNode` 提供，其余旧实现不再被执行。
