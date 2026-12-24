# Scriban 使用方法

本文主要说明**模板里能拿到哪些变量**，并给出几个业务写法示例。Scriban 自身的语法、条件和过滤器用法请查 [Scriban 官方仓库](https://github.com/scriban/scriban)；各节点的字段、默认行为与失败规则见 [Prompt 模板（Scriban）](../PromptTemplates.md)。

> **模板是可信扩展，不是沙箱。** 它可以修改传入对象的公开成员，也可以调用宿主或其他可用函数执行 IO。运行时不会拦截或专门告警，只通过节点编辑器提示和文档提醒；语法或渲染失败则返回 `TEMPLATE_RENDER_ERROR`。

## 1. 怎么启用

- `FragmentNode` / `AdvancedFragmentNode`：打开 `UseScriban`，直接编辑 `Content`；高级片段只渲染 `Content`，其他结构字段保持原样。
- 其他支持模板的节点：打开 `UseScriban`，编辑 `Template`（自动命名还提供 `SystemTemplate`）。
- `DynPromptSlotNode` 没有开关：在注入槽节点上编辑 `Template`，默认 `{{ content }}`，保持旧行为。

所有 `UseScriban` 默认关闭，关闭时旧字段和旧格式照常生效。打开后使用新模板字段；旧占位符 `{conversation}`、`{0}` 不会自动转换成 Scriban，具体新旧字段对照见 [Prompt 模板（Scriban）](../PromptTemplates.md)。

## 2. 所有模板共享的执行上下文

无论模板来自哪个节点，都能直接使用下面这些变量。它们不需要在节点里声明，在片段、合并、记忆、搜索、变量注入、Compact、自动命名、Decision 和 DynPrompt 槽位模板中都可用。

### 2.1 常用值

| 变量 | 含义 |
|---|---|
| `user` | 当前用户名，读取 `KVData("User", "username")`，未配置时为 `"User"`；与旧 `{{user}}` 宏的取值一致 |
| `char` | 当前角色名，`agent.Name`，为空时退回 Agent Guid 字符串；与旧 `{{char}}` 宏一致 |
| `chat_name` / `agent_name` | 当前对话名 / 角色名文本 |
| `chat_guid` / `agent_guid` | 当前对话 / Agent 的 Guid 字符串 |
| `pipeline` | 当前管线：`"pre"` 或 `"post"` |
| `node_id` / `node_name` | 当前前生成节点的 Id / 显示名；后生成阶段为 null |
| `round_index` | 后生成轮次序号（从 0 开始）；前生成阶段为 null |
| `response_text` | 本轮模型回复正文；仅后生成阶段有值，前生成阶段为 null |
| `cancellation_requested` | 当前取消令牌是否已请求取消 |

### 2.2 变量与共享状态

| 变量 | 含义 |
|---|---|
| `runtime_variables` | Agent + 当前对话变量的合并结果；同名时对话变量覆盖 Agent 变量。对象字段可读到分组后的值，按名字访问可用下标，例如 `runtime_variables["tone"]` |
| `agent_variables` / `chat_variables` | 仅 Agent 范围 / 仅当前对话范围的变量映射 |
| `shared_state` | 本轮/跨轮共享状态字典的**真实引用**：前生成取 `Transient.SharedState`，后生成取 `PostGenerationEnv.SharedState` |
| `shared_state_count` | 共享状态键数量 |

变量映射是渲染时的值快照；修改它们不会写回 `KVData`。`shared_state` 是原始字典引用，模板对它的合法赋值会影响当前环境。

### 2.3 对话、上下文与工具

| 变量 | 含义 |
|---|---|
| `chat` / `agent` | 当前 `Chat` / `Agent` 原始对象引用 |
| `chat_messages` | 当前活动消息路径的 Scriban 数组快照，元素是原始 `Message` 对象 |
| `all_messages` | 包括隐藏分支在内的全部消息数组快照，元素是原始 `Message` 对象 |
| `chat_message_count` / `all_message_count` | 活动消息数 / 全部消息数 |
| `context_fragments` / `pre_fragments` | 本轮上下文的原始 `ContextSegment` 数组快照：前生成是当前 `Transient.Fragments`，后生成是 `PreFragments` |
| `fragment_count` | 上下文片段数量 |
| `tools` | 本轮可用工具的原始 `IToolV2` 数组快照；前生成取 `Transient.Tools`，后生成取 `PostGenerationEnv.Tools` |
| `tool_count` | 工具数量 |

这里刻意避开了节点专用名称：合并/Decision 的 `fragments`、Compact/自动命名的 `messages`、变量注入的 `variables` 仍是各节点处理后的业务数据；需要原始上下文时用 `context_fragments`、`chat_messages`、`runtime_variables`。

### 2.4 原始执行环境

| 变量 | 含义 |
|---|---|
| `context` | 原始 `PreNodeExecutionContext` 或 `PostNodeExecutionContext` |
| `env` | 原始 `PreGenerationEnv` 或 `PostGenerationEnv` |
| `persistent` | 原始 `PersistentEnv` |
| `transient` | 前生成阶段的原始 `TransientEnv`；后生成阶段为 null |
| `api` | 前生成阶段选择的 `APISetting`，未选择时为 null；后生成阶段为 null |
| `generation_context` | 生成级 `GenerationContext`（能力集、描述符与资源） |
| `environment_descriptor` | 当前生成环境描述（来源、Guid、显示名等） |
| `capabilities` / `resources` | 当前能力集 / 生成级资源袋 |
| `response_message` | 后生成的原始 `ChatMessage` 响应；前生成阶段为 null |
| `current_message` | 后生成当前 assistant `Message`，可能为 null；前生成阶段为 null |
| `loop_directive` | 后生成循环指令当前值；前生成阶段为 null |
| `tool_calls_handled` / `chat_mutated` | 后生成节点的工具接管/对话改动标记；前生成阶段为 null |
| `cancellation_token` | 当前取消令牌 |

`context`、`env`、`persistent`、`transient`、`chat`、`agent`、`shared_state`、`cancel_token` 等不复制成只读 DTO，拿到的是可读写成员的真实对象引用。原始 C# 属性按 Scriban 的命名规则映射为小写/下划线形式，例如：

- `{{ chat.name }}`、`{{ chat.guid }}`、`{{ chat.messages }}`、`{{ chat.create_time }}`；
- `{{ agent.name }}`、`{{ agent.guid }}`、`{{ agent.greeting }}`、`{{ agent.tags }}`；
- `{{ env.transient.fragments }}`、`{{ env.transient.shared_state.route }}`（前生成）；
- `{{ env.response_text }}`、`{{ env.response_message.content }}`、`{{ env.round_index }}`（后生成）；
- `{{ context.env.persistent.chat.name }}`、`{{ persistent.kv_data }}`。

顶层集合是数组快照，方便遍历和取数量；需要实时集合或调用原始对象成员时走 `chat.messages`、`transient.fragments`、`persistent.*` 等原始引用。对真实对象赋值会生效（是否应该修改由可信模板作者自行负责）。

## 3. 各节点专用变量

以下变量与共享上下文同时存在；节点专用变量会覆盖同名共享变量。

| 节点 | 节点专用变量 |
|---|---|
| `FragmentNode` / `AdvancedFragmentNode` | 无节点专用变量，只使用共享上下文与模板表达式 |
| `MergeFragmentsNode` | `fragments`（`index`、`role`、`content`）、`count`、`target_role` |
| `MemoryRetrieveNode` | `memories`（去重后的 `id`、`content`、`score`、`tags`、`updated_at`）、`memory_text`、`memory_count`（原始命中数）、`profile` |
| `WebSearchAutoNode` 注入模板 | `query`、`provider`、`result_count`、`max_content_chars`、`formatted_results`、`results`（`index` 从 1 开始；`title`、`url`、`published_date`、`source`、`snippet`、`content`、`score`） |
| `VariableInjectNode` | `variables`（`name`、`value`、`text`、`type`、`scope`）、`formatted_variables`、`variable_count` |
| `AutoCompactNode` | `conversation`、`transcript`、`previous_summary`、`messages`（`sender`、`role`、`content`、`tool_calls`、`has_tool_calls`、`images_omitted`）、`message_count`、`candidate_count` |
| `ApplyCompactNode` | `summary`、`source`、`hash`、`compressed_count`、`compressed_through_message_id`、`created_at_utc`、`anchor_message_id` |
| `AutoChatNameNode` | `conversation`、`current_title`、`messages`（`role`、`content`）、`message_count`；系统模板与用户模板共享同一模型 |
| Decision `FullConversation` | `conversation`、`fragments`（`index`、`role`、`content`）、`count` |
| `DynPromptSlotNode` | `content`、`items`（`name`、`content`）、`count`、`added_name`、`added_content` |

`messages.tool_calls` 每项字段为 `id`、`name`、`arguments`。`formatted_results`、`formatted_variables`、`conversation`、`memory_text` 是兼容用的旧格式文本；需要自行排版时使用对应的结构化数组。

## 4. 业务示例

以下示例都可以直接放入对应节点的模板；示例只用来说明变量怎么组合，措辞按业务替换即可。

### 4.1 让片段自动称呼当前用户和角色

在任意片段节点的 `Content` 里写：

```scriban
你正在扮演{{ char }}，与{{ user }}对话。
当前会话：{{ chat_name }}。

继续遵循角色设定，不要以 AI 助手的身份称呼自己。
```

换角色、换对话或用户改名时不需要改模板。`{{ char }}`、`{{ user }}` 也正好对应旧 `STStyleMacroNode` 的两个宏名；在 Scriban 模板中直接使用这两个共享变量即可，不需要再经过旧宏节点。

### 4.2 只在有会话变量时追加输出约束

在普通片段中使用共享变量，不依赖变量注入节点。下面示例假定 Agent 或当前对话里已经定义了 `language`、`response_style` 变量：

```scriban
{{ if chat_variables.language }}请始终使用 {{ chat_variables.language }} 回答。{{ end }}
{{ if runtime_variables.response_style }}回答风格：{{ runtime_variables.response_style }}。{{ end }}
```

`runtime_variables` 已合并 Agent 与当前对话变量；想区分两个作用域时再用 `agent_variables` / `chat_variables`。

### 4.3 记忆召回只给模型看正文和标签

在 `MemoryRetrieveNode` 的 `Template` 中：

```scriban
以下是与本轮话题相关的长期记忆：
{{ for memory in memories }}{{ if memory.tags }}- [{{ memory.tags }}] {{ memory.content }}
{{ else }}- {{ memory.content }}
{{ end }}{{ end }}
```

不需要把内部 id、相似度分数或整段旧包装发给模型；需要调试召回时再临时加上 `{{ memory.score }}`。

### 4.4 搜索结果带来源和发布时间

在 `WebSearchAutoNode` 的 `Template` 中：

```scriban
为“{{ query }}”找到的参考资料（{{ provider }}，共 {{ result_count }} 条）：
{{ for result in results }}
[{{ result.index }}] {{ result.title }}
链接：{{ result.url }}
{{ if result.source }}来源：{{ result.source }}
{{ end }}{{ if result.published_date }}时间：{{ result.published_date }}
{{ end }}{{ if result.snippet }}摘要：{{ result.snippet }}
{{ end }}{{ end }}
```

节点原有的 `Header` 仍会作为普通文本放在这个结果块前面，适合保留总的任务指令。

### 4.5 压缩交接摘要时保留工具动作

在 `AutoCompactNode` 的 `Template` 中，业务要求可以随项目改写：

```scriban
请为“{{ chat_name }}”整理一份可继续工作的交接摘要，只输出摘要。
必须保留：用户目标、已确认事实、决定、约束、未完成任务、关键名称和数字。
{{ if previous_summary }}
已有摘要：
{{ previous_summary }}
{{ end }}
{{ for message in messages }}[{{ message.role }}] {{ message.content }}
{{ for call in message.tool_calls }}  调用 {{ call.name }}，参数 {{ call.arguments }}
{{ end }}{{ end }}
```

这里使用的是节点整理后的 `messages`（已跳过重新生成中的占位消息），不是原始 `chat_messages`。如果只想沿用旧格式，无需自己遍历消息，使用默认模板或 `{{ conversation }}` 即可。

### 4.6 自动命名时给标题生成器更多线索

在 `AutoChatNameNode` 的 `Template` 中，可以同时利用当前标题、最近消息和本轮回复：

```scriban
请为当前对话起一个简短标题，只输出标题，使用对话语言。
当前标题：{{ current_title }}
最近对话：
{{ for message in messages }}{{ message.role }}: {{ message.content }}
{{ end }}
本轮回复：{{ response_text }}
```

`response_text` 是共享上下文提供的模型本轮回复；`messages` 是节点按旧规则截断后的对话列表。后生成阶段还可以读取 `{{ user }}`、`{{ chat_name }}`、`{{ runtime_variables.tone }}` 等共享值。

### 4.7 DynPrompt 槽位按词条名统一加前缀

在 `DynPromptSlotNode` 的 `Template` 中：

```scriban
<dynamic_rules count="{{ count }}" user="{{ user }}">
{{ for item in items }}- [{{ item.name }}] {{ item.content }}
{{ end }}</dynamic_rules>
```

每次词条插入都会按最新 `items` 和 `content` 整体重新生成整个槽位；`added_name`、`added_content` 可用于标记本次新增项。

## 5. 使用提醒

- **排错先看变量名**：严格模式下引用不存在的变量或字段会返回 `TEMPLATE_RENDER_ERROR`；拼错不会静默变空。检查 `runtime_variables` 与其他节点的专用变量是否同名混淆。
- **旧宏兼容**：片段模板开启 Scriban 后，`{{ user }}`、`{{ char }}` 取共享上下文值；`STStyleMacroNode` 仍是旧的全局替换节点，不需要同时套用两种机制。
- **联网搜索的 Header**：`Header` 是普通文本，只有结果块使用 Scriban 模板。搜索工具的返回格式与查询改写提示词不受此模板影响。
- **变量注入的旧字段**：`VariableInjectNode` 的旧 `template` 是 `string.Format`；打开 Scriban 后请编辑新 `Template`。节点自己的 `variables` 是数组，不是共享的 `runtime_variables` 映射。
- **自动命名有两个模板**：`SystemTemplate` 和 `Template` 共享同一执行上下文；任一模板失败都会在调用模型前中止。
- **后生成专属值**：`response_text`、`response_message`、`current_message`、`round_index`、`loop_directive`、`tool_calls_handled`、`chat_mutated` 只在后生成节点有值；前生成节点中这些键为 null。`transient`、`api`、`node_id`、`node_name` 则在前生成有值、后生成为 null。
- **外部读写**：对共享状态、`chat`、`agent` 等真实对象的赋值会生效；IO/对外赋值没有运行时拦截或专项告警，只在节点提示和文档中提醒。不要执行来源不可信的模板。
