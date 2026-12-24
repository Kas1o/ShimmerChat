# Prompt 模板（Scriban）

ShimmerChatBuiltin 使用 [Scriban](https://github.com/scriban/scriban) 7.7.0 作为可编辑 Prompt 的模板引擎。模板属于**可信的作者扩展**，不是隔离或沙箱机制。

本文是各节点的完整字段、变量与行为参考；想按“共享变量 / 节点专用变量 / 业务示例”查阅，请看 [Scriban 使用方法](./使用方法/ScribanUsage.md)。

> **警告：不要让不可信来源控制模板。**  
> Scriban 模板可以读取传入数据、修改传入对象的公开成员，也可以调用宿主或其他可用函数执行 IO。运行时不会拦截这些操作，也不会针对 IO 或对外赋值额外告警；相关限制只写在节点编辑器提示和本说明里。只有模板解析或渲染失败才会以 `TEMPLATE_RENDER_ERROR` 中止当前节点。

## 1. 通用规则

- 语法为 Scriban 的文本模板，例如 `{{ expression }}`、`{{ for item in items }}...{{ end }}`、`{{ if condition }}...{{ end }}`。
- 渲染启用严格变量模式：引用不存在的变量会显式失败，不会悄悄渲染为空字符串。
- 语法错误、运行期错误或超出输出限制都会返回失败，**不自动回退到旧格式**。
- 每个 `UseScriban` 开关默认关闭；关闭时各节点保持原有的硬编码或旧占位符行为。旧配置无需迁移即可继续使用。
- 开关打开后使用的是新模板字段，旧字段原样保留用于关闭时的兼容路径。旧 `{conversation}` / `{input}` / `{0}` 语法不会自动转换成 Scriban；需要自行改写为新字段。
- 下列变量名与嵌套字段名均为渲染模型里的固定名称，大小写按表中写法使用。

### 所有模板共享的执行上下文

除了下文各节点的专用变量，**每个 Scriban 模板**还会注入同一套执行上下文。节点专用变量若与共享变量同名会覆盖共享值；当前命名已避开冲突（原始片段/消息/变量映射使用 `context_fragments`、`chat_messages`、`runtime_variables` 等名称）。

| 分组 | 顶层变量 |
|---|---|
| 常用值 | `user`、`char`、`chat_name`、`agent_name`、`chat_guid`、`agent_guid`、`pipeline`（`"pre"` / `"post"`）、`node_id`、`node_name`、`round_index`、`response_text`、`cancellation_requested` |
| 变量与状态 | `runtime_variables`（Agent 与对话变量合并，对话覆盖 Agent）、`agent_variables`、`chat_variables`、`shared_state`、`shared_state_count` |
| 对话与上下文 | `chat`、`agent`、`chat_messages`、`all_messages`、`chat_message_count`、`all_message_count`、`context_fragments`、`pre_fragments`、`fragment_count`、`tools`、`tool_count` |
| 原始环境与服务 | `context`、`env`、`persistent`、`transient`、`api`、`generation_context`、`environment_descriptor`、`capabilities`、`resources`、`response_message`、`current_message`、`loop_directive`、`tool_calls_handled`、`chat_mutated`、`cancellation_token` |

- `user` 与 `char` 分别与旧 ST 宏的当前用户名、角色名取值一致，因此在 Scriban 模板中可以直接写 `{{ user }}` / `{{ char }}`。
- `context` / `env` / `persistent` / `chat` / `agent` / `shared_state` 等是**真实对象引用**，属性按 Scriban 默认规则映射为 `chat.name`、`env.transient.fragments`、`env.response_text` 等；对它们的合法赋值会影响当前执行环境。顶层集合和变量映射是渲染时的数组/值快照，原始实时集合通过 `chat.messages`、`transient.fragments` 等访问。
- 前生成提供 `transient`、`api`、`node_id`、`node_name`，后生成这些值为 null；后生成提供 `response_text`、`response_message`、`current_message`、`round_index`、`loop_directive`、`tool_calls_handled`、`chat_mutated`，前生成这些值为 null。其余变量两种管线都可用。
- 完整分类说明和业务示例见 [Scriban 使用方法](使用方法/ScribanUsage.md)。

## 2. 片段节点

| 节点 | 开关 | 模板字段 | 可用变量 |
|---|---|---|---|
| `FragmentNode` | `UseScriban` | `Content` 本身 | 无节点专用变量；可使用上面的共享执行上下文 |
| `AdvancedFragmentNode` | `UseScriban` | `Content` 本身 | 无节点专用变量；可使用上面的共享执行上下文 |

- 关闭时 `Content` 按字面文本发送，其中的 `{{ ... }}` 不会解释。
- `AdvancedFragmentNode` 只渲染 `Content`；`Thinking`、`ImagesJson`、`ToolCallsJson`、`CustomPropertiesJson` 与 `ToolCallId` 均保持字面值或原有 JSON/结构解析，不参与模板。

## 3. 上下文注入节点

### 3.1 合并片段 `MergeFragmentsNode`

- `UseScriban` 默认关闭；`Template` 为 Scriban 模板。
- 可用变量：
  - `fragments`：数组，元素字段为 `index`（从 0 开始）、`role`（`system` / `user` / `assistant` / `tool_result` 等）、`content`。
  - `count`：片段数量。
  - `target_role`：合并后的目标角色，小写字符串（`system` / `user` / `assistant`）。
- 没有片段时与旧行为一致，直接成功返回，不渲染模板。渲染失败时原片段保持不变。

### 3.2 记忆召回注入 `MemoryRetrieveNode`

- `UseScriban` 默认关闭；`Template` 默认保持旧包装格式。
- 可用变量：
  - `memories`：按 `content` 去重后的数组（保留首次出现的顺序）；元素字段为 `id`、`content`、`score`、`tags`、`updated_at`（ISO 8601 字符串）。
  - `memory_text`：去重后正文用 `\n---\n` 连接好的文本。
  - `memory_count`：原始命中数量（不是去重后的数量）。
  - `profile`：使用的嵌入配置显示名。
- 没有命中时与旧行为一致，不注入片段。渲染失败时不注入半成品片段。

### 3.3 联网搜索结果注入 `WebSearchAutoNode`

- `UseScriban` 只控制**注入的结果块**；`Header` 仍作为纯文本说明前缀，在模板输出前用一个空行隔开。
- 可用变量：
  - `query`：本次实际使用的查询词（包括被 LLM 改写后的结果）。
  - `provider`：解析后的搜索服务显示名。
  - `result_count`：结果条数。
  - `max_content_chars`：节点/配置用于截断摘要与正文的长度上限。
  - `formatted_results`：旧 `WebSearchFormatter.FormatResults` 生成的完整文本，默认模板为 `{{ formatted_results }}`。
  - `results`：数组，`index` 从 1 开始；元素字段为 `title`（无标题时为 `(untitled)`）、`url`、`published_date`、`source`、`snippet`、`content`、`score`。`snippet` / `content` 已按旧规则截断，缺失文本为 `""`，`score` 可为空。
- 此模板不影响 `WebSearchToolV2` 返回给模型的工具结果格式，也不涉及“用 LLM 改写查询词”的提示词。
- 搜索失败、跳过策略和无结果处理保持原样；模板渲染失败会直接返回 `TEMPLATE_RENDER_ERROR`，不会按 `OnFailure` 静默跳过。

### 3.4 变量注入 `VariableInjectNode`

- `UseScriban` 默认关闭。
  - 关闭：使用旧 `template` 字段作 `string.Format` 模板，`{0}` 接收旧的 `name: value` 多行文本。
  - 打开：使用 `Template` 字段，旧 `template` 不参与。
- 可用变量：
  - `variables`：数组，元素字段为 `name`、`value`（原始值：字符串/整数/浮点数）、`text`（旧格式的字符串值）、`type`（`string` / `int` / `float`）、`scope`（`agent` / `chat`）。
  - `formatted_variables`：旧的 `name: value` 多行文本。
  - `variable_count`：变量数量。
- 即使没有变量，旧模式也会注入包装后的空列表；Scriban 模式同样会渲染模板（默认得到空标签）。

## 4. Compact 节点

后生成的 `RequestCompactNode` 不在此模板范围内，保持字面提示消息。

### 4.1 自动压缩 `AutoCompactNode`

- `UseScriban` 默认关闭。关闭时旧 `PromptTemplate` 必须包含 `{conversation}`；打开时使用 `Template`，不再要求旧占位符。
- 可用变量：
  - `conversation`：旧格式的完整文本；有旧摘要时包含 `Previous compact summary:` 与 `New messages to incorporate:` 包装。
  - `transcript`：仅本轮候选消息的旧格式转录，不含旧摘要包装。
  - `messages`：候选消息数组，跳过正在重新生成的占位消息；元素字段为 `sender`（原始 sender 值）、`role`（`User` / `Assistant` / `System` / `Tool Result`）、`content`、`tool_calls`（每项含 `id`、`name`、`arguments`）、`has_tool_calls`、`images_omitted`。
  - `previous_summary`：已有摘要正文，没有时为 null。
  - `message_count`：`messages` 的条数（跳过正在重新生成的消息之后）。
  - `candidate_count`：送入模板前的候选区域原始条数。
- 默认 Scriban 模板沿用旧指令并用 `{{ conversation }}` 插入文本。
- 模板在调用模型之前渲染；失败时不调用 API、不保存新锚点。阈值、哈希校验、锚点写入与摘要语言处理保持原样。

### 4.2 应用压缩 `ApplyCompactNode`

- `UseScriban` 默认关闭，关闭时原样注入摘要。打开时用 `Template` 生成注入内容，默认 `{{ summary }}` 与原行为等价。
- 可用变量：
  - `summary`：锚点 `CompactData.Text`。
  - `source`：摘要来源（`pre_generation_auto` / `post_generation_request`）。
  - `hash`：压缩哈希。
  - `compressed_count`：被压缩消息数（即 `CompressedCount`）。
  - `compressed_through_message_id`：最后一条被压缩消息 Id，可为空。
  - `created_at_utc`：ISO 8601 时间字符串。
  - `anchor_message_id`：锚点消息 Id。
- 没有摘要锚点时仍为空操作，不渲染模板。模板只改变注入正文；角色、Metadata 与片段替换规则不变。渲染失败时不改动已有片段。

## 5. 自动命名 `AutoChatNameNode`

- `UseScriban` 默认关闭。关闭时使用旧 `PromptTemplate`（`{conversation}` 占位）和内置系统提示词。
- 打开时使用两个 Scriban 字段，二者共享同一模型：
  - `SystemTemplate`：系统消息，默认是旧的标题生成指令。
  - `Template`：用户消息，默认是旧的用户提示词并把 `{conversation}` 改成 `{{ conversation }}`。
- 可用变量：
  - `conversation`：旧格式文本，包含 `[Current Title: ...]` 头部和按旧规则截断的 User/Assistant 行。
  - `current_title`：当前对话标题。
  - `messages`：数组，元素为 `role`（`User` / `Assistant`）与 `content`；最近历史每条最多 500 字符，本轮回复最多 1000 字符，已按旧规则截断。
  - `message_count`：`messages` 条数。
- 系统或用户模板任一渲染失败都会在调用模型前中止。生成标题后的去引号、长度限制和写入策略不变。

## 6. Decision 输入拼接

`DecisionInputSource` 新增两个继承给所有决策类节点的字段：

- `UseScriban` 默认关闭，且**只对 `FullConversation` 模式生效**；`UserInput` / `CustomCode` 行为不变。
- `Template` 默认 `{{ conversation }}`，启用后替换内置的 `[role]` 标签拼接。
- 可用变量：
  - `conversation`：旧的完整拼接文本。
  - `fragments`：数组，元素字段为 `index`（从 0 开始）、`role`（`user` / `assistant` / `system` / `tool_result`）、`content`。
  - `count`：片段数量。
- 没有任何片段时仍报 `DECISION_INPUT_NO_MESSAGES`，不渲染模板。模板解析或渲染失败返回 `TEMPLATE_RENDER_ERROR`，不会调用决策模型。编辑器的“完整对话”模式区域提供开关与模板输入框，并显示可信模板警告。

## 7. DynPrompt 注入槽 `DynPromptSlotNode`

注入槽从“空消息占位 + 直接追加文本”改为**带模板的片段**：

- `Template` 默认 `{{ content }}`，因此旧配置默认输出与原来完全一致；该字段始终是 Scriban 模板，没有单独的关闭开关。没有词条插入时槽位仍为空，不提前渲染。
- 每次 `DynPromptNode` 的 `InjectionSlot` 词条插入时，先累积原始数据，再按槽位模板**整体重新渲染**槽位正文；不是在上一次渲染结果后继续追加。多个词条按匹配顺序逐条插入，每条插入后都会重渲染一次。
- 可用变量：
  - `content`：所有已插入词条的原始正文，按换行 `\n` 连接。
  - `items`：数组，元素字段为 `name`（词条名）、`content`（词条正文）。
  - `count`：已插入词条数量。
  - `added_name` / `added_content`：本次正在插入的词条名与正文。
- 模板与原始累积数据随片段 Metadata 保存；默认模板只把 `content` 当普通字符串输出，不会把词条正文里的 `{{ ... }}` 再次当模板解析。
- 单次插入渲染失败返回 `TEMPLATE_RENDER_ERROR`，该次插入不会改动槽位正文或累积数据。
- 代码中保留 TODO 注释：当前是逐次插入即重渲染；如果以后出现多节点/大批量写入，考虑先收集全部词条，再由专门的槽位渲染节点一次性生成并提交。

## 8. 不在本模板范围内

- 变量注入之外的 `DynPrompt` 触发规则 DSL 仍是独立语言，不替换为 Scriban；词条正文只在注入槽模板的 `items` / `added_content` 等变量中作为数据使用。
- `STStyleMacroNode` 的 `{{user}}` / `{{char}}` 全局替换仍是旧节点机制；Scriban 模板已通过共享变量 `user` / `char` 提供相同取值，使用 Scriban 的片段不要同时再套该宏节点。模板输出后若又被传入含旧宏的未渲染文本，仍可能被该全局节点再次扫描，需自行避免混用。
- 图像生成的自定义 ComfyUI 工作流仍使用独立的 `{{参数名}}` JSON 占位符引擎；代码中已留注释，未来可能需要迁移到 Scriban，但当前保留 JSON 内外转义语义，不与 Prompt 模板混用。
- 工具说明、工具结果信封、WebSearch 查询改写提示词与后生成 `RequestCompactNode` 不在本次接入范围。
