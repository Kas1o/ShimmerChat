# Scriban 使用方法

这份文档教你怎么在 ShimmerChat 的节点里写 Scriban 模板。完整字段/变量清单和行为边界见 [Prompt 模板（Scriban）](../PromptTemplates.md)；遇到不熟悉的过滤器或语法，可再查 [Scriban 官方仓库](https://github.com/scriban/scriban)。

> **先记住信任边界**：Scriban 模板是给可信作者使用的扩展，不是沙箱。模板可以修改传入对象的公开成员，也可以调用宿主或其他可用函数执行 IO。运行时不会拦截或专门告警，只靠节点编辑器提示和文档提醒；只有解析/渲染失败会返回 `TEMPLATE_RENDER_ERROR`。

## 1. 怎么启用

1. 选中支持模板的节点（例如「合并片段」「自动压缩」「自动命名」）。
2. 打开「使用 Scriban 模板」（`UseScriban`）。它默认关闭；关闭时旧配置和旧字段照常工作。
3. 编辑对应的 Scriban 模板字段（大多数叫 `Template`；两个片段节点直接编辑 `Content`）。
4. 保存预设并运行一轮生成，检查实际进入模型的文本。

例外：

- **DynPrompt 注入槽**没有单独的开关，`Template` 始终是 Scriban 模板，默认 `{{ content }}`，等价于旧行为。
- **联网搜索**只模板化结果块；`Header` 仍是普通文本前缀，不受 Scriban 影响。
- **Decision** 只有在输入来源选「完整对话」时才显示模板开关；用户输入和自定义代码模式不使用它。

旧字段与新字段不要混用：

| 节点 | 关闭时字段 | 打开后字段 |
|---|---|---|
| 自动压缩 | `PromptTemplate`，占位符 `{conversation}` | `Template`，例如 `{{ conversation }}` |
| 自动命名 | `PromptTemplate`，占位符 `{conversation}`，以及内置系统提示 | `Template` + `SystemTemplate` |
| 变量注入 | `template`，`string.Format` 的 `{0}` | `Template` |
| 联网搜索 | 内置结果格式 + `Header` | `Template` 生成结果块，`Header` 仍作前缀 |

旧占位符 `{conversation}`、`{0}` 在 Scriban 里只是普通文本，不会自动替换。

## 2. 第一个模板

从最简单的片段节点开始：新建「片段」节点，把 `Content` 写成：

```scriban
本轮固定优先级：{{ 3 + 4 }}
```

打开该节点的「使用 Scriban」后，进入上下文的文本是 `本轮固定优先级：7`。关闭开关则原样发送 `{{ 3 + 4 }}`。

片段节点本身不提供变量，适合练手表达式或输出纯文本；需要读取数据时，用下面的合并、记忆、搜索等节点。

## 3. 基本语法

模板由普通文本和 `{{ ... }}` 标签组成：文本原样输出，标签里的表达式输出结果。标签本身不进入输出。

### 3.1 输出与取值

```scriban
查询词：{{ query }}
第一条来源：{{ results[0].title }}
```

- 变量名和字段名区分拼写，按各节点的文档使用小写名称。
- 可以访问嵌套字段，如 `message.content`、`result.url`。
- 支持算术和字符串拼接：`{{ 20 + 22 }}`、`{{ query + " 的资料" }}`。

### 3.2 条件

```scriban
{{ if previous_summary }}
已有摘要：
{{ previous_summary }}
{{ else }}
这是首次压缩。
{{ end }}
```

`if` 把 null、空字符串、空数组等视为假。`previous_summary` 属于「始终提供、但可能为 null」的变量，可以这样判断；如果变量名根本不存在或拼错，严格模式会报错，而不是当作空值。

判断对象的布尔字段：

```scriban
{{ for result in results }}{{ if result.snippet }}摘要：{{ result.snippet }}
{{ end }}{{ end }}
```

比较字符串：

```scriban
{{ for fragment in fragments }}{{ if fragment.role == "system" }}系统设定：{{ fragment.content }}
{{ end }}{{ end }}
```

### 3.3 循环

```scriban
{{ for fragment in fragments }}[{{ fragment.role }}] {{ fragment.content }}
{{ end }}
```

- `for 变量 in 数组` 与 `end` 成对出现。
- 循环嵌套适合处理消息里的工具调用：`for message in messages` 里面再 `for call in message.tool_calls`。
- 数值范围也可以循环：`{{ for index in 1..3 }}{{ index }}{{ end }}` 输出 `123`。
- `数组.size` 可直接取数量，例如 `{{ memories.size }}`。

### 3.4 过滤器与管道

`|` 把左边的值传给右边的函数。以下是常用且可直接使用的写法：

```scriban
{{ query | string.upcase }}
{{ query | string.replace "rust" "Rust" }}
[{{ "  hello  " | string.strip }}]
{{ memories | array.map "content" | array.join "\n---\n" }}
```

分别得到大写查询词、替换后的文本、去掉首尾空白的文本，以及把每条记忆的 `content` 用 `\n---\n` 连接的结果。更多函数见 Scriban 官方仓库的说明；不存在的变量或函数不会静默变成空字符串。

### 3.5 控制空白

标签外的换行和空格都是真实输出。如果循环后出现多余空行，先调整标签位置，再考虑用 `{{~` / `~}}` 裁掉紧邻空白：

```scriban
{{~ for fragment in fragments ~}}[{{ fragment.role }}] {{ fragment.content }} {{~ end ~}}
```

这会把所有片段输出为同一行；普通 `{{ for ... }}` 写法则会保留模板里的换行。

### 3.6 输出字面双大括号和注释

启用模板后，想输出字面量 `{{` 或 `}}`，可以用字符串表达式：

```scriban
输出格式示例：{{ "{{" }}answer{{ "}}" }}
```

结果是 `输出格式示例：{{answer}}`。如果整段本来就是普通文本而不是模板，关闭开关最省事。

注释用 `{{ # 说明 }}`，不会出现在输出里。

## 4. 节点模板示例

下面示例按节点实际提供的变量编写，可以直接作为起点，再替换成自己的措辞。默认模板已经能保持旧格式；只有想改变表达方式时再改它。

### 4.1 合并片段 `MergeFragmentsNode`

用角色标签包住每段内容：

```scriban
[合并后的上下文，共 {{ count }} 段，目标角色 {{ target_role }}]
{{ for fragment in fragments }}<{{ fragment.role }}>
{{ fragment.content }}
</{{ fragment.role }}>
{{ end }}
```

适合改成分隔线、Markdown 标题或只保留部分角色。没有片段时节点直接成功返回，不会渲染模板。

### 4.2 记忆召回注入 `MemoryRetrieveNode`

只展示正文并加一行数量说明：

```scriban
以下是本轮召回的长期记忆（原始命中 {{ memory_count }} 条，去重后 {{ memories.size }} 条）：
{{ for memory in memories }}
- {{ memory.content }}
{{ end }}
```

想保留旧格式直接使用默认模板即可。`memory_text` 是已经拼好的旧正文；`memories` 适合逐条排版或附带 `score`、`tags` 等字段。

### 4.3 联网搜索结果注入 `WebSearchAutoNode`

自己控制每条结果的版式：

```scriban
关于“{{ query }}”的搜索结果（来源：{{ provider }}）：
{{ for result in results }}
[{{ result.index }}] {{ result.title }}
链接：{{ result.url }}
{{ if result.snippet }}摘要：{{ result.snippet }}
{{ end }}{{ if result.published_date }}发布时间：{{ result.published_date }}
{{ end }}{{ end }}
```

- `index` 从 1 开始，`title` 在原始标题为空时是 `(untitled)`。
- `snippet`、`content` 已经按长度限制截断；缺失文本是空字符串，可以配合 `if` 省略空行。
- 想完全保留旧的结果格式，写 `{{ formatted_results }}` 即可（这也是默认模板）。
- 模板上面的「结果说明文本」`Header` 仍是普通前缀，不会按 Scriban 解释。

### 4.4 变量注入 `VariableInjectNode`

用自定义格式列出会话/角色变量：

```scriban
<variables count="{{ variable_count }}">
{{ for variable in variables }}{{ variable.name }} = {{ variable.value }} ({{ variable.type }})
{{ end }}</variables>
```

`value` 是原始类型值，适合模板里比较或计算；`text` 是旧格式使用的字符串值。`formatted_variables` 保留旧的 `name: value` 多行文本，所以从旧 `template` 迁移时只需把 `{0}` 改成 `{{ formatted_variables }}` 并打开开关。

### 4.5 自动压缩 `AutoCompactNode`

用结构化消息生成摘要请求（示例保留主要目标，可按需要精简）：

```scriban
请把下面的对话压缩成可继续工作的交接摘要，保留用户目标、事实、决定、约束、未完成任务和关键标识。
只输出摘要，使用对话的语言。
{{ if previous_summary }}
已有摘要（可合并到新摘要中）：
{{ previous_summary }}
{{ end }}
{{ for message in messages }}[{{ message.role }}] {{ message.content }}
{{ for call in message.tool_calls }}  tool_call {{ call.id }} {{ call.name }}({{ call.arguments }})
{{ end }}{{ if message.images_omitted }}  [images omitted]
{{ end }}{{ end }}
```

- `messages` 已跳过正在重新生成的占位消息，并给出 `sender`、`role`、`content`、`tool_calls`、`has_tool_calls`、`images_omitted`。
- 不想逐条排版时，`conversation` 是包含旧摘要包装的旧格式完整文本，`transcript` 只含新候选消息的转录。
- 模板在调用压缩模型之前渲染；失败不会发请求或写入锚点。

### 4.6 应用压缩 `ApplyCompactNode`

给注入的摘要加一个清晰外壳：

```scriban
<compact_summary compressed="{{ compressed_count }}" source="{{ source }}">
{{ summary }}
</compact_summary>
```

默认 `{{ summary }}` 与原样注入完全一致。角色、Metadata、哈希校验和片段替换规则不由模板控制。

### 4.7 自动命名 `AutoChatNameNode`

系统提示 `SystemTemplate`：

```scriban
You are a concise title generator. Reply with only the title in the conversation's language.
```

用户提示 `Template`：

```scriban
请根据以下对话起一个简短标题（最多 8 个词），只输出标题。
当前标题：{{ current_title }}
{{ for message in messages }}{{ message.role }}: {{ message.content }}
{{ end }}
```

两个模板共享 `current_title`、`messages`、`message_count` 和 `conversation`。`messages` 里的历史与本轮回复已经按旧规则截断，不需要再手动截。标题生成后的去引号和长度清理仍由节点负责。

### 4.8 Decision 输入拼接

仅「完整对话」模式启用后，可用下面的模板替代内置 `[role]` 标签：

```scriban
{{ for fragment in fragments }}<{{ fragment.role }}>
{{ fragment.content }}
</{{ fragment.role }}>
{{ end }}
```

`fragments` 的 `role` 是 `user`、`assistant`、`system`、`tool_result` 等小写名称；`conversation` 是旧格式文本，`count` 是数量。没有片段时仍直接报 `DECISION_INPUT_NO_MESSAGES`。

### 4.9 DynPrompt 注入槽 `DynPromptSlotNode`

在槽位节点上设置 `Template`，不要误改 `DynPromptNode` 的词条：

```scriban
<dynamic_rules count="{{ count }}">
{{ for item in items }}- [{{ item.name }}] {{ item.content }}
{{ end }}</dynamic_rules>
```

- 每次有词条插入，槽位都从全部已插入词条重新生成，而不是在旧渲染结果后面追加。
- 只要把全部正文包在一起，可以写 `<rules>{{ content }}</rules>`；`content` 是按换行连接的原始正文。
- `items`、`count`、`added_name`、`added_content` 适合按词条名排版或区分本次新增项。
- 没有词条匹配时槽位保持为空，不会提前渲染模板。

## 5. 常见问题

### 模板报 `TEMPLATE_RENDER_ERROR`

节点返回错误且 Details 里通常带 Scriban 的变量名或位置信息。先检查：

- 变量名是否属于当前节点（例如片段节点没有 `messages`，合并节点用 `fragments`）；
- 拼写和层级是否正确，如 `message.content` 不是 `message.Content`；
- 是否把旧语法 `{conversation}` 当成 Scriban 变量写进了模板；
- 是否使用了当前模型里不存在的可选字段。固定字段可能为 null，但拼错的字段不会自动变 null。

启用后解析或渲染失败会直接中止该节点，**不会悄悄回退**到旧格式。修好模板再运行。

### 打开开关但输出没变化

- 确认保存了预设，并运行了使用该预设的新一轮生成。
- 自动压缩、自动命名、变量注入要改的是新字段 `Template`（自动命名还有 `SystemTemplate`），不是旧字段。
- DynPrompt 注入槽的模板在「DynPrompt 注入槽」节点上；词条内容本身仍是原样正文。
- 某段文本可能还被 `STStyleMacroNode` 或其他节点处理；检查节点顺序。

### 控制字符或换行太多

普通文本、换行和缩进都会输出；调整标签位置，或对小块使用 `{{~ ... ~}}` 去掉紧邻空白。不要把一个 `{{ for ... }}` 标签和 `{{ end }}` 拆到不同文本块里。

### 输出里需要保留双大括号

用 `{{ "{{" }}` 和 `{{ "}}" }}` 输出字面标记；如果整段只是想让模型看到的原始示例，并且不依赖模板变量，直接关闭该节点的 Scriban 开关更简单。

### 只想小改默认 Prompt

保留各节点默认模板，只改指令文字，先不要动 `conversation`、`summary` 等取值。例如自动压缩可以继续用 `{{ conversation }}` 传完整旧格式上下文，只重写前面的摘要要求；需要逐条控制消息时再改用 `messages`。

### 和其他模板/宏混用要注意什么

- `STStyleMacroNode` 的 `{{user}}`、`{{char}}` 是旧宏，不是 Scriban 变量。同一段文本不要同时交给 Scriban 和该宏节点解释；使用 Scriban 的片段的 `Content` 里写旧宏会被当作表达式。
- 图像生成的自定义 ComfyUI 工作流使用独立的 `{{参数名}}` JSON 占位符引擎，那里不是 Scriban。
- DynPrompt 触发规则 DSL（正则、与/或/非）也不是 Scriban；只有注入槽的 `Template` 是。词条内容作为 `items`、`content` 等变量输出时不会被再次解析成模板。

### 渲染限制

单次模板输出超过 10,000,000 字符，或非字符串值转字符串超过 1,000,000 字符时会显式失败。避免在模板里用无限递归或对超大数据做重复拼接；生成结束后立刻失败好过静默截断 Prompt。
