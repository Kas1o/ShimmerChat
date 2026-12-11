# MCP 集成（Model Context Protocol）

ShimmerChat 通过官方 **MCP C# SDK**（`ModelContextProtocol` / `ModelContextProtocol.Core` 2.2.x）接入 MCP，
并提供两块界面 + 一个前生成节点：

| 组成 | 位置 | 职责 |
|------|------|------|
| `McpToolsetPage` | 全局设置面板 `panel.mcp_toolset` | 管理 MCP 服务器端点、工具暴露范围、资源上下文注入 |
| `McpAgentPanel` | Agent 配置页插件区 `panel.mcp_agent` | 选择该 Agent **要求加载**的端点（加载清单），决定聊天侧栏显示什么 |
| `McpChatPanel` | 聊天页侧栏 `panel.mcp_chat` | 只加载当前 Agent 清单中的端点，异步连接、应用 PROMPTS 模板、面板内直接发送 |
| `McpPreGenerationNode` | 前生成管线节点 `node.mcp_toolset` | 应用某个已配置端点：注册工具 + 注入资源上下文 |

---

## 1. 为什么使用官方 SDK

MCP 规范仍在快速演进（已发布 `2024-11-05` / `2025-03-26` / `2025-06-18` / `2025-11-25` / `2026-07-28`），
其中 `2026-07-28` 移除了 `initialize` 握手与会话，`2025-11-25` 是最后一个「握手时代」版本。
官方 SDK 内部实现了**双时代（dual-era）探测**与版本协商，并同时提供 STDIO 与 HTTP 两种传输，
因此本项目把协议层与传输层完全交给 SDK，自己只实现「配置 / 暴露策略 / UI / 节点」。

---

## 2. 传输模式

端点的 `Transport` 字段决定传输方式。

### 2.1 STDIO（本地进程）

使用 SDK `StdioClientTransport`：启动子进程，通过 stdin/stdout 交换**换行分隔**的 JSON-RPC 消息。
stderr 仅作为日志通道（转发到 `ILogger`，绝不会被当作协议消息）。

| 配置字段 | 说明 |
|----------|------|
| `Command` | 可执行文件或命令名（如 `npx`、`uvx`、`node`） |
| `Arguments` | 命令行参数，设置页中每行一个 |
| `Environment` | 附加环境变量，每行 `KEY=VALUE` |
| `InheritEnvironment` | 是否继承宿主进程环境变量（默认开启） |
| `WorkingDirectory` | 工作目录，留空使用宿主目录 |
| `InitializationTimeoutSeconds` | 握手超时，默认 30 秒 |

配置示例（`Arguments` 文本域内容）：

```
-y
@modelcontextprotocol/server-filesystem
D:\data
```

### 2.2 协议版本：`ProtocolMode`

SDK 在 `ProtocolVersion` 为 null（默认）时会先向服务端发 `server/discover` 探测 `2026-07-28`（无握手时代），
不支持时才回退到 `initialize` 握手。很多现有服务端不识别该方法且**不回响应**，于是客户端会一直等到探测超时，
日志里出现一条 `Client (ShimmerChat …) client initialization error … TaskCanceledException`，然后才回退——
功能正常，但会白等一次超时并刷错误日志。

因此端点提供 `ProtocolMode`：

| `ProtocolMode` | SDK `ProtocolVersion` | 行为 |
|----------------|----------------------|------|
| `Legacy`（**默认**） | `2025-11-25` | 直接 `initialize` 握手，**不探测**、无探测超时日志 |
| `Auto` | `null` | SDK 探测 + 自动回退；探测超时被限制为 `min(握手超时, 5s)` |
| `Modern` | `2026-07-28` | 仅无握手新版协议，服务端不支持则直接失败（不降级） |

`ProtocolMode` 属于连接指纹的一部分：切换它会丢弃旧连接重建。

### 2.3 Streamable HTTP（首选）→ SSE（回退）

使用 SDK `HttpClientTransport`，`HttpMode` 映射到 `HttpTransportMode`：

| `HttpMode` | SDK 值 | 行为 |
|------------|--------|------|
| `AutoDetect`（默认） | `HttpTransportMode.AutoDetect` | **先尝试 Streamable HTTP，服务端不支持时自动回退到 2024-11-05 的 HTTP+SSE** |
| `StreamableHttp` | `HttpTransportMode.StreamableHttp` | 仅 Streamable HTTP |
| `Sse` | `HttpTransportMode.Sse` | 仅旧版 HTTP+SSE |

设置页与测试连接结果都会提示当前是否处于 SSE 回退状态。

`Headers` 用于需要鉴权的服务端，每行 `名称: 值`：

```
Authorization: Bearer <token>
```

---

## 3. 设置页：MCP 工具集

路径：设置面板 → **MCP 工具集**（插件面板页 `/pluginpanel/panel.mcp_toolset`）。

- **端点 CRUD**：添加 / 删除 / 放弃修改 / 保存全部。端点标识 `Id` 由名称派生（字母、数字与下划线），
  用作工具名前缀（`mcp_{Id}_{tool}`），可在设置页内随时修改（铅笔按钮 → 输入 → Enter 应用，Esc 取消）。
- **稳定引用键 `Key`**：每个端点在创建时固化一个 `Key`，节点通过它引用端点。修改 `Id` 只影响显示与工具名前缀，
  **不会让已保存的节点配置失效**。旧数据没有 `Key` 时，读取阶段会把当时的 `Id` 固化为 `Key`（懒迁移）。
  克隆端点会分配新的 `Key`，避免两个端点争抢同一批节点引用。
- **保存前的本地校验**：名称为空、标识非法、命令/URL 缺失、URL 非 http(s)、环境变量与请求头格式错误、
  标识或引用键重复等都会在页面顶部列出，校验不通过不会写入 KVData。新 Id 不能与任何端点的 Id 或 Key 重名，
  否则节点解析会出现歧义。
- **测试连接**：建立一次真实连接并枚举工具 / 资源 / 提示词模板，结果（含服务端名称、协商协议版本、
  SSE 回退提示、服务端 instructions）只显示在面板内，**不弹窗**。
- **工具暴露范围**：`ExposeTools` 总开关 + 逐工具勾选。未在清单中显式配置的工具按
  `ToolsEnabledByDefault` 处理；测试连接后会为新发现的工具补齐当前默认状态，不留下「隐式条目」。
  只读 / 破坏性标注（`annotations.readOnlyHint` / `destructiveHint`）会以徽标提示，仅作 UX 参考，**不是安全边界**。
- **资源上下文**：`ResourceInjection` 三态
  - `不注入`：不读取任何资源；
  - `注入勾选项`：只读取逐条勾选的资源；
  - `注入全部`：读取端点列出的全部资源，但显式取消勾选的条目仍排除。
  - `ResourceCharBudget` 为总字符预算，超出时保留靠前的块并在末尾标注被省略的 URI；单个资源另有
    `PerResourceCharLimit`（16000 字符）上限并标注截断。
- **按需资源工具**：`ExposeResourceReadTool` 会额外注入一个 `read_mcp_resource` 工具，
  模型传入 `uri` 读取资源，传空则返回该端点的资源清单。
- **日志级别**：`LogLevel` 四档（`关闭` / `仅错误` / `信息` / `详细`，级别从低到高 Off &lt; Error &lt; Info &lt; Debug），
  控制该端点在调试面板的日志量与 STDIO 服务端 stderr 转发；默认 `信息`。

存储位置：`KVData` 空间 `Mcp`，键 `servers`，内容为 `McpEndpointConfig[]` 的 JSON。
Agent 级加载清单（§4）也存放在同一空间，键 `agent_{AgentGuid:N}`。
读取失败（JSON 损坏 / `null` / 目录含 `null` 条目）不会静默降级，而是抛出 `McpConfigException` 并由调用方呈现；
旧版/手改数据中显式为 `null` 的集合字段（`Arguments`/`Environment`/`Headers`/`Tools`/`Resources`）会在读取时归一化为空集合，避免触发 `NullReferenceException`。
删除端点不会级联修改各 Agent 的加载清单：残留引用会在该 Agent 的配置面板与聊天侧栏中标记为「已删除」，由用户决定移除或重建。

---

## 4. Agent 级加载清单（MCP 侧栏配置）

聊天侧栏（`McpChatPanel`）**不再显示全局所有端点**：它只加载当前 Agent
「要求加载」的端点。这份清单由 Agent 配置页的插件面板 `panel.mcp_agent`
（`McpAgentPanel`）维护，位于 Agent 设置 → 插件区域。

| 能力 | 说明 |
|------|------|
| 清单列表 | 只列出清单中的端点（名称、传输方式、可用状态），顺序即侧栏顺序 |
| 添加 | 从全局端点目录里单选添加；已在清单中的端点不会出现在下拉里 |
| 全部添加 | 把全局端点目录中的**全部**端点写入清单（清单只表达「要求加载」，不做任何过滤） |
| 移除 / 清空 | 移除单个端点；清空需二次确认。都不主动销毁连接，交给租约释放与空闲回收 |
| 悬空标记 | 端点被删除后标「已删除」，不静默消失 |

存储：`KVData` 空间 `Mcp`，键 `agent_{AgentGuid:N}`，内容为
`{"Endpoints":["<稳定引用键>", ...]}`。

- 只存稳定 `Key`（不是可编辑的 `Id`），所以改显示名/Id 不会让清单失效；
- 清单顺序即聊天侧栏的显示顺序；
- 清空 = 写入空清单；读取时与「从未配置」同样解析为空清单，
  两者语义一致——都表示「不要求加载任何端点」；
- 读取失败（JSON 损坏 / 根节点为 `null`）抛 `McpConfigException`，面板显式报错，
  且只提供「清空并重写损坏的清单」这一条出口——绝不把损坏数据当成空清单（否则侧栏会静默消失）；
- 清单与 Agent 变量一样按 `AgentGuid` 存在 `KVData` 里，**不随 Agent 导出/导入迁移**
  （端点目录本身也是全局配置，不会随 Agent 导出，因此清单里的引用在目标环境同样无法解析）。

`McpAgentBindingStore.Resolve` 把清单解析为两类结果，调用方必须全部呈现：

| 结果 | 含义 | 呈现 |
|------|------|------|
| `Loadable` | 目录中存在 | 正常建连并显示 |
| `MissingKeys` | 清单引用但目录中不存在（端点被删除） | 侧栏与配置面板都列出键名，配置面板可移除 |

行为约定：

1. **没有要求加载的端点**（从未配置或清单为空）时侧栏不显示端点，并提示去 Agent 设置中配置；
   侧栏提供「载入全部端点」按钮作为旧行为（显示全部端点）的显式迁移入口，
   只在用户点击时写配置，加载过程绝不自动写、也不静默回退。该操作写入目录中的全部端点。
2. 清单非空但**全部不可用**时，侧栏显式说明原因，不回退到其它端点。
3. 从清单移除端点**不会**主动让注册表丢弃连接：其它组件（如聊天面板）可能仍持有该端点的租约，
   强行失效会销毁它正在使用的会话。侧栏在下一次重载时释放租约，连接随 2 分钟空闲回收自然淘汰。
4. 配置面板本身也只列清单中的端点（外加悬空标记），不会被全局端点列表淹没。
5. 与 §5 的前生成节点相互独立：节点按自己的 `EndpointId` 取端点并加载，
   清单只决定**侧栏展示面**；两者都不改变对方的语义。
6. 聊天侧栏不订阅清单变更：修改清单后，侧栏在**下一次重载或切换对话**时生效
   （面板刻意不引入跨组件的配置推送，避免与连接生命周期纠缠）。

---

## 5. 前生成节点：MCP 工具集

`McpPreGenerationNode` 位于 Pre-Generation 管线，把某个端点应用到本次生成。

| 属性 | 说明 |
|------|------|
| `EndpointId` | 端点引用键（稳定 `Key`），编辑器通过 `mcp_endpoints` 选项提供器从设置页已配置的端点中选择；留空时节点显式失败。旧节点里保存的旧 `Id` 会在读取端点目录时被固化成 `Key`，因此无需迁移。 |
| `ExposeTools` | 是否把该端点的工具注册进 `TransientEnv.Tools` |
| `ToolsSelectedOnly` | 只暴露设置页中显式勾选的工具 |
| `ResourceInjection` | 资源注入模式：`沿用端点配置` / `不注入` / `按勾选` / `全部` |
| `ExposeResourceReadTool` | 额外注入按需读取资源的工具 |
| `InjectServerInstructions` | 把服务端自报的 `instructions` 写成 system 片段 |
| `FailurePolicy` | 连接/枚举失败时的处理：`Fail`（默认，中止本轮）或 `Skip`（跳过该端点继续，并写告警日志） |

执行流程：

1. 读取端点目录 → 未配置 / 未找到 → 返回带错误码的 `NodeResult.Failure`（不静默跳过）；
2. 建立（或复用）会话；连接失败（进程起不来、握手失败、超时）→ 按 `FailurePolicy` 决定 `SERVICE_ERROR` 或跳过该端点；
3. `tools/list` → 按暴露策略注册 `IToolV3` 桥接（传递 `CancellationToken`，遵守取消契约）；失败 → 同上；
4. `resources/read` → 按注入策略写入 system 片段并带上预算与截断标注；失败 → 同上；
5. 按端点 `LogLevel` 写入调试输出（工具数 / 片段数 / 注入模式）。

### 连接生命周期：`McpRegistry`

MCP 连接由 **`McpRegistry`（进程级静态单例，完全位于内置插件内）** 统一持有，
聊天面板与前生成节点共用同一个连接池。

- **租约模型**：`AcquireAsync(config)` 增加引用计数并返回 `McpEndpointLease`；
  释放租约只减计数，计数归零后进入 `IdleTimeout`（2 分钟）保活，超时才真正关闭连接。
  因此同一对话的连续多轮生成、面板重载、面板与生成并发，**都不会重复拉起进程/重复握手**。
- **配置驱动重建**：连接指纹只包含传输字段（命令/参数/环境/工作目录/URL/HTTP 模式/请求头/握手超时）。
  暴露策略（工具勾选、资源注入、日志级别）变化**不会**触发重连；传输字段变化则自动丢弃旧连接重建。
- **失败负缓存**：连接失败后进入 `FailureBackoff`（30 秒）窗口，窗口内直接回报同一次失败，
  不再让每个调用方各自等满握手超时。配置非法（本地可判定）**不计入**负缓存。
- **失效**：设置页保存后调用 `InvalidateAll()`；仍被租约占用的连接不立即打断，
  会在租约全部释放后自然淘汰。
- **进程退出**：通过 `AppDomain.ProcessExit` 尽力关闭全部连接，避免留下孤儿子进程。
- **能力缓存**：`tools/resources/prompts` 缓存挂在会话实例上；连接复用时能力清单自动复用，
  需要强制刷新时调用 `McpEndpointSession.InvalidateCapabilities()`。

> 不依赖 `PersistentEnv.Resources`：连接不再随一次生成的生命周期被创建/销毁，
> 而是跟着进程存活。这使 MCP 完全不需共享库或主项目提供任何专属机制。

---

## 6. 聊天面板：MCP 对话

`McpChatPanel` 是 `PanelDisplayPlace.Chat` 面板，出现在聊天页侧栏（与变量面板同级）。

- **只加载要求加载的端点**：端点清单来自当前 Agent 的加载清单（§4），而不是全局端点目录。
  未配置清单时侧栏为空并给出配置入口；清单中的悬空引用会在面板内逐个列出。
- **不阻塞渲染**：面板挂载/切对话时，生命周期方法**立即返回**，连接在后台进行。
  MCP 握手（含失败的端点要等满超时）若在 `OnParametersSetAsync` 中 await，会让整个对话界面在连接完成前不可交互。
- **并行连接**：全部端点先以「连接中」列出，再**并行**取租约（不同端点互不阻塞；同一端点并发取用会合并）。
  串行会让总耗时随端点数线性叠加（N × 握手超时）。
- **重载不重连**：点「重新加载」只重新取一次租约并刷新能力清单，连接仍由 `McpRegistry` 复用。
- **自动重载开关**：勾选（默认）时进入面板即后台加载；取消勾选则不主动建连，只在点「重新加载」时连。
  切对话时仍会释放上一对话的连接，避免残留子进程。
- **失败只在面板内提示**：连接失败、枚举失败、资源读取失败、发送失败都渲染为面板内的错误块，
  **全程不弹窗**；加载中显示进度，全部失败时给出汇总提示。
- **渲染快照**：后台任务只改写状态集合的**结构外**内容，渲染遍历只读快照，避免「集合已被修改」异常。
- **折叠不振荡**：`<details>` 的 `open` 是静态属性，折叠状态完全交给浏览器，不在 `ontoggle` 里回写状态。
  若把 `open` 绑定到组件字段并在 `ontoggle` 中取反，重渲染会把属性写回相反值，再次触发 `ontoggle`，
  形成振荡——这是早期“面板闪烁”的根因。
- **交互超时**：提示词渲染与资源读取各自带独立超时，不借用重载用的取消令牌，避免按钮永久卡在「处理中」。
- **PROMPTS 模板应用**：
  1. 展开某个提示词模板，按 `prompts/list` 返回的 `arguments` 生成参数表单（必填项标注 `*`）；
  2. 参数缺失时在面板内提示并拒绝调用，不做隐式补默认值；
  3. 调用 `prompts/get` 得到多条消息，压平为可直接发送的文本（多消息时插入 `<!-- role -->` 注释）；
  4. 可**替换输入区**、**追加到输入区**，或直接**发送**。
- **面板内直接发送**：面板自带输入区（草稿由 `IPanelDraftStore` 按对话缓存，折叠或切回不丢失），
  通过 `ChatPanelContext.SendAsync` 把消息作为当前对话的用户消息入队并启动生成，**不经过主输入框**。
- **工具 / 资源视图**：只读展示哪些工具会被暴露给模型、哪些资源会进入上下文（与节点策略同源计算）。

### 插件面板的宿主契约

聊天面板不再直接接收页面实例，而是接收 `ChatPanelContext`：

```csharp
[Parameter] public ChatPanelContext? PanelContext { get; set; }
```

它提供：

| 成员 | 说明 |
|------|------|
| `Chat` / `Agent` | 与页面**同一实例**的活对象（不是快照），读写即时可见，避免同步问题 |
| `MessageStore` | 面板自行增删消息时使用 |
| `Draft` / `DraftKey` / `DraftStore` | 由宿主缓存的输入草稿 |
| `IsGenerating()` | 页面是否存在活跃生成 |
| `RequestRefreshAsync()` | 请求宿主重绘 |
| `SendUserMessageAsync(text)` | 面板内直接发送并启动生成 |
| `InsertIntoInputAsync(text, append)` | 写入主输入框（不发送） |
| `RegisterEventHandler(handler)` | 等价 `EventHandlerReg`，接收对话事件 |

页面只向内暴露这一份契约，**不会把页面对象引用交给插件**。
旧参数 `ChatGuid` / `AgentGuid` / `EventHandlerReg` 继续注入，既有面板无需改动。

---

## 7. 工具命名与参数映射

MCP 工具名允许 `.`、`/` 等字符，而 OpenAI 的 `function.name` 只接受 `[A-Za-z0-9_-]` 且不超过 64 字符。
暴露给模型的工具名统一为：

```
mcp_{端点 Id}_{净化后的工具名}
```

这里的“端点 Id”是可编辑的 `Id`，不是节点引用用的稳定 `Key`；修改 Id 后重新生成即可得到新的工具名前缀。

净化会把非法字符替换为 `_`，超长时保留前缀并追加 6 位短哈希以保证唯一（`McpToolBridge.BuildExposedName`）。
短名也存在 sanitize 碰撞的可能（如 `a/b` 与 `a_b` 都净化为 `a_b`）：添加工具时若检测到暴露名已被占用，
会用原始工具名的短哈希追加后缀（`McpToolBridge.BuildUniqueExposedName`）并写调试日志，绝不静默丢弃。

`inputSchema`（JSON Schema）→ SharperLLM 的扁平 `parameters`：

- 标量类型直接映射（`number`/`integer` → Number，`boolean` → Boolean，`array` → Array，`object` → Object，其余 String）；
- `anyOf`（常见于可空字段）取第一个非 `null` 的具体类型；
- `required` 数组决定参数的必填标记；`enum` 映射为参数枚举；
- Object / Array 参数会把原始 schema 片段写进参数描述，让模型知道如何构造合法 JSON。

工具返回内容：`text` 原样拼接；`resource_link` 转为链接标注；`audio` 与非图像二进制标注「类型 + 字节数」省略；
`structuredContent` 以 JSON 追加；`isError=true` 时在开头标注 `[MCP tool '...' reported an error]`。

图像（`image` 内容块，以及声明为 `image/*` 或未声明类型的二进制资源）会被**附加到工具结果**，
不再只留一行省略标注：

- 格式按文件头识别（`ImageMimeDetector`），声明类型必须与内容一致；不一致、格式不支持、超过
  `ImageAttachmentRules.MaxBytes`（20 MiB）或超过单条结果 `MaxPerMessage`（5 张）时，该张图像被跳过，
  文本里写明原因，同时写 `LogWarning`——不静默丢弃，也不把坏数据硬塞给模型。
- 通过校验的图像经 `IImageAttachmentService.SaveGeneratedAsync` 落盘（与生成图像一样获得稳定的
  `/userimages/...` 链接），再写入 `ToolResult.Images`；`PostToolCallNode` 把它写进 tool_result 消息的
  `Message.Images`，下一轮构建请求时变成多模态内容块。
- **落盘前按该端点的 `ImageOutputProcessing` 配置处理**（端点编辑面板「返回图像处理」可编辑）：
  `FollowGlobal`（默认）跟随全局上传处理设置、`Original` 原样落盘、`Custom` 按端点自定义的像素预算
  与算法缩放压缩。每次工具调用时折算，全局设置热切换立即生效；语义与边界见
  [ImageAttachments.md](ImageAttachments.md)。旧端点配置无该字段时按「跟随全局」处理。
- 落盘失败返回 `TOOL_OUTPUT_WRITE_FAILED`（并清理已写入的部分），不返回「看似成功但没有图」的结果。
- 无图像存储服务时退化得更早：会话直接以 `DescribeOnly` 渲染，文本明确写「未注入上下文」。
- 资源注入（`McpPreGenerationNode` 的 fragments）与设置页的资源预览只能放文本，因此使用
  `McpImageOutput.DescribeOnly`，资源里的图像只标注省略。

工具执行走 `IToolV3` 结构化接口：参数 JSON 非法返回 `ToolResult.Fail(TOOL_INVALID_ARGUMENTS)`，
协议/连接/服务端拒绝等预期内失败返回 `ToolResult.Fail(TOOL_SERVICE_ERROR)`（附技术详情，由执行节点写进 DebugOutput）；
`CancellationToken` 贯穿到 SDK 调用，用户/宿主取消时抛 `OperationCanceledException` 而不是伪造失败。
是否继续由 `ToolCallLoop.continueOnToolError` 决定。

---

## 8. 本地化 Key

| 前缀 | 用途 |
|------|------|
| `panel.mcp_toolset*` / `panel_mcp.*` | 设置页 |
| `panel.mcp_chat*` / `panel_mcp_chat.*` | 聊天面板 |
| `panel.mcp_agent*` / `panel_mcp_agent.*` | Agent 级加载清单配置面板 |
| `node.mcp_toolset*` / `prop.mcp_toolset.*` | 前生成节点 |
| `node_err.mcp_*` | 节点错误信息 |
| `mcp_err.*` | 配置校验错误 |

---

## 9. 已知取舍

- **不做 resources/subscribe 与 prompts 变更订阅**：面板按需重载（`Reload` / `Auto reload`），
  避免为长连接引入额外生命周期管理。
- **不做 OAuth**：HTTP 端点通过自定义 `Headers` 提供静态凭据；需要交互式 OAuth 的服务端暂不支持。
- **音频与其它二进制不入上下文**：图像会落盘并附加到 tool_result（见 §7），音频与非图像二进制仍只标注省略，
  避免把无用的 base64 灌进 prompt。
- **面板与节点共享连接**：`McpChatPanel` 与 `McpPreGenerationNode` 都通过 `McpRegistry` 取租约，
  因此浏览面板期间触发生成不会为同一端点多拉一个子进程。
- **侧栏不做隐式全量回退**：旧版侧栏显示全部端点，现在只显示 Agent 加载清单中的端点。
  迁移入口是清单面板/侧栏的「全部添加」/「载入全部端点」按钮——必须显式点击，避免配置语义静默变化。
- **端点没有「启用/停用」状态**：是否使用端点只由 Agent 加载清单（侧栏）与前生成节点的
  `EndpointId`（生成管线）决定。旧数据里的 `Enabled` 字段在读取时被忽略，不会被当成另一种开关。
- **静态单例而非 DI 服务**：插件服务由宿主按需实例化（无单例注册通道），
  连接池必须跨组件存活，因此由 `McpRegistry.Instance` 静态持有；
  代价是单元测试需显式 `ResetForTests()` 隔离。
