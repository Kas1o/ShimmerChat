# Compact 系统使用说明

Compact 系统把很长的聊天历史压缩成一段摘要，后续生成只发送摘要和新消息，从而减少上下文长度。

系统分成两类角色：

- **摘要产生者（compact 源）**：负责生成摘要，并把摘要保存到某条消息的持久化 `Metadata` 中。
- **摘要消费者**：前生成节点，读取摘要并替换掉旧消息。

目前有两种摘要产生者：

| 产生者 | 节点 | 什么时候用 |
|--------|------|-----------|
| 前生成自动 compact | `自动 compact` | 想让历史超过阈值时自动压缩，不需要用户操作 |
| 后生成要求 compact | `请求 compact` | 想让模型先输出一份交接摘要，再继续对话 |

两种产生者写入的资料格式完全一样，所以消费者不需要关心摘要来自哪一种。

---

## 最短可用搭建：自动 compact

在前生成树中按下面顺序放节点：

```text
系统提示（片段节点等）
  → API 选择
  → 自动 compact
  → 附加聊天消息
  → 应用 compact
  → 其它工具/片段节点
```

要点：

1. `自动 compact` 必须排在 `API 选择` **之后**，因为它使用当前环境里的 API；没有 API 会直接报错 `API_UNAVAILABLE`。
2. `自动 compact` 必须排在 `附加聊天消息` **之前**，这样它新插入的摘要消息会出现在本轮历史里。
3. `应用 compact` 必须排在 `附加聊天消息` **之后**，它只处理已经加载出来的片段。
4. 如果不需要自动摘要，只保留普通历史即可；`应用 compact` 在没有摘要时什么也不做。

默认参数下，`自动 compact` 会保留最近 2 条消息，其余部分达到 20 条或 8000 字符时，用当前 API 生成摘要。可以按需要调整：

| 属性 | 作用 |
|------|------|
| 最少消息数 | 待压缩区域达到多少条消息时触发 |
| 最少字符数 | 待压缩区域达到多少字符时触发；和消息数满足任意一个即可 |
| 保留最近消息数 | 最新几条消息不进入压缩 |
| 校验已有哈希 | 在已有摘要上再次压缩前，先校验旧摘要是否仍然有效 |
| 旧提示词模板 | 关闭 Scriban 时使用；必须保留 `{conversation}` |
| 使用 Scriban 模板 | 默认关闭；打开后改用下方的模板字段，不再检查 `{conversation}` |
| Scriban 提示词模板 | 打开 Scriban 后生成摘要用的模板，默认沿用旧摘要指令并通过 `{{ conversation }}` 插入完整文本；也可使用 `transcript`、`messages`、`previous_summary`、`message_count`、`candidate_count` 等变量自行排版 |

`AutoCompactNode` 的 Scriban 模板在调用模型之前渲染。语法错误、未知变量等渲染失败返回 `TEMPLATE_RENDER_ERROR`，不会调用 API 或写入新锚点；旧 `PromptTemplate` 原样保留用于关闭开关时的兼容路径，不会自动转成 Scriban。完整变量与可信模板警告见 [Prompt 模板（Scriban）](../PromptTemplates.md)。

后生成的 `请求 compact` 不提供模板，仍是可编辑的字面提示消息。

---

## 最短可用搭建：后生成请求 compact

前生成树只需要普通历史和一个消费者：

```text
系统提示
  → API 选择
  → 附加聊天消息
  → 应用 compact
```

后生成树加入 `请求 compact`：

```text
请求 compact
```

执行过程：

1. 模型正常回复完一轮后，`请求 compact` 追加一条提示消息，要求模型输出交接摘要。提示消息的角色可以选（默认 `user`）。
2. 节点自动设置 `Continue`，让生成继续下一轮。
3. 模型输出交接摘要后，这个节点把该条 assistant 回复的正文写成 compact 数据，写入这条回复的 `Metadata`，并把回复消息本身作为新的摘要锚点。
4. 默认会移除临时提示消息。
5. 下次生成时，前面的 `应用 compact` 就会用这份摘要代替旧历史。

如果当前响应带工具调用，节点会先跳过，等后续纯文本回复再发起 compact 请求；模型在收到提示后如果又调用了工具，也会保留待处理标记，等下一次纯文本响应再捕获。

注意：`请求 compact` **每次被执行且没有待处理请求时都会发起一次压缩请求**。如果不想每轮都压缩，请把它放进 `后处理条件分支` 的分支里，或只在需要压缩的后生成预设里使用。按上下文长度触发的完整搭建见[下文](#按上下文长度自动触发-compact后生成)。提示请求的待处理标记保存在提示消息的持久化 `Metadata` 中，生成中断后仍能被识别。

---

## 按上下文长度自动触发 compact（后生成）

后生成阶段可以先把本轮总上下文长度写入 SharedState，再用 `后处理条件分支` 判断是否达到阈值，达到时才执行 `请求 compact`。

### 计算本轮上下文长度

有两个节点，都是把结果按整型 token 数写入指定的 SharedState 键：

| 节点 | 数据来源 | 适用场景 |
|------|----------|----------|
| `上下文长度（Usage）` | 本轮响应的生成元信息 `usage.total_tokens`（OpenAI Chat Completion） | provider 返回 usage，数值精确 |
| `上下文长度（Tokenizer）` | 用配置的 Tokenizer 编码 `PreFragments` 的每条片段文本与本轮响应文本后求和 | provider 不返回 usage，或需要本地估算 |

规则：

- `上下文长度（Usage）` 只识别 OpenAI Chat Completion 的 `usage.total_tokens`。响应没有生成元信息、没有 `usage`、缺少 `total_tokens` 或字段类型非法时直接失败（`DATA_MISSING` / `PARSE_ERROR`），不会写入 SharedState。
- `上下文长度（Tokenizer）` 读取「Tokenizer 配置」面板保存的多配置列表：节点可在「Tokenizer 配置」属性里指定一份配置，留空则跟随面板中当前使用的配置。旧版单路径 `Tokenize/local_vocab_path` 会在首次读取时自动迁移为 `default` 配置并设为当前。没有任何配置、所选配置路径为空、文件不存在、加载失败或编码失败都会显式失败。它统计片段与本轮响应的正文、thinking 和工具调用文本，**不包含**角色标记、工具定义、图像等协议开销，因此只是估算值，不等同于 provider 计费 token。
- 两个节点都要求 SharedState 键非空。SharedState 由 Pre 管线与后生成管线跨轮共用，因此后生成写入的值可以被后续节点、后续轮次读取。
- 推荐用 `后处理回退执行` 组合两者：先尝试 Usage，字段缺失时自动回退到 Tokenizer，只有所有分支都失败才终止本轮：

```text
后处理回退执行
├─ 上下文长度（Usage）       SharedState 键 = context_tokens
└─ 上下文长度（Tokenizer）   SharedState 键 = context_tokens
```

`后处理回退执行` 从上到下执行回退列表，遇到第一个成功的节点即停止；所有分支失败时本轮失败，并在错误详情里列出每个分支的错误码与消息。失败分支的副作用**不会回滚**，所以上面的 Usage 节点只在读取成功后写 SharedState，回退到 Tokenizer 时不会留下无效值。回退列表为空会直接失败。

### 达到阈值时请求 compact

把上一步接进 `后处理条件分支`，选择 `SharedState` 数据源，使用数值比较运算符（`GreaterThanOrEqual`、`GreaterThan`、`LessThan` 等）判断阈值：

```text
后处理回退执行
├─ 上下文长度（Usage）       键 = context_tokens
└─ 上下文长度（Tokenizer）   键 = context_tokens
  → 后处理条件分支
      数据源: SharedState
      SharedState 键: context_tokens
      运算符: GreaterThanOrEqual
      值: 8000
      Then: 请求 compact
```

要点：

1. 阈值比较针对的是**本轮回复之后**的总上下文长度：Tokenizer 节点把本轮响应计入，Usage 的 `total_tokens` 也包含 completion。
2. `后处理条件分支` 读取不到 SharedState 键（或值为空）时走 Else 分支，不会误触发 compact；如果长度节点直接失败且没有被回退列表兜住，整轮生成会失败，不会继续。
3. `请求 compact` 只放在 Then 分支里。它在每次执行且没有待处理请求时都会发起压缩请求，条件分支负责限制触发时机；工具调用轮次仍由 `请求 compact` 自己跳过，等后续纯文本回复再捕获。
4. 这套 SharedState 触发方式只作用于后生成的 `请求 compact`；前生成的 `自动 compact` 仍按自己的消息数/字符数阈值触发，不读取这个 SharedState 键。

---

## 摘要存在哪里

摘要保存在一条“锚点消息”的 `Metadata["compact"]` 中，内容是 JSON，包含：

- `text`：摘要 / 交接正文；
- `source`：来源（`pre_generation_auto` 或 `post_generation_request`）；
- `hash`：锚点之前所有消息的 SHA-256；
- `compressed_count`：被压缩的消息数量；
- `compressed_through_message_id`：最后一条被压缩消息的 Id；
- `created_at_utc`：创建时间。

锚点语义很简单：

> 锚点之前的消息都被压缩；锚点自己的正文不参与回放；只把 `text` 注入上下文，锚点之后的消息照常发送。

因此前生成自动 compact 会插入一条系统锚点消息，后生成请求 compact 则直接把模型输出的交接回复当作锚点。

消息和 Metadata 的持久化后端与目录位置见 [数据存储说明](KVDataStorage.md)。

---

## 片段节点（System Prompt 等）会怎样

Compact 只处理当前活动分支上的对话消息（`Chat.Messages`），不处理前生成片段：

- 由片段节点插入的 System Prompt、记忆、联网搜索等片段不参与哈希，也不会被压缩或删除；
  每次生成仍会按节点树原样注入。
- 摘要产生者和消费者都只以活动分支中锚点之前的消息计算 / 校验哈希，
  范围完全一致，不会因为前面有 System Prompt 片段而对不上。
- `应用 compact` 只删除 `附加聊天消息` 生成的、带有来源 `message_id` 且属于被压缩前缀的片段；
  片段节点生成的片段没有来源标记，会保留在原来的相对位置。

例如 System Prompt 片段放在历史前面、对 `m0 m1` 做 compact 后：

```text
应用前：[System Prompt] [m0] [m1] [锚点] [m3]
应用后：[System Prompt] [compact(system)]      [m3]
```

如果自行编写的节点在 `自动 compact` 之后、`应用 compact` 之前改动了锚点之前活动路径的
消息（编辑内容、增删节点，或切换/改造分支导致前缀变化），默认的哈希校验会发现并报
`COMPACT_HASH_MISMATCH`；关闭校验才会继续使用旧摘要，此时需要自行确保摘要仍然正确。

> 从旧版扁平消息迁移到消息树后，旧锚点的哈希不再包含全局 `Order`，因此与当前算法的前缀
> 哈希不一致时会按同样的严格策略失败，不会自动重算或替换摘要；需要在界面重新执行一次 compact。

---

## 摘要消费者：应用 compact

`应用 compact` 读取 `附加聊天消息` 转发过来的消息 Metadata，做三件事：

1. 找到最新一条 compact 锚点；
2. 校验哈希（默认开启）；
3. 删除锚点之前的所有聊天片段和锚点自身，在原来的位置插入一条 compact 片段。

可配置项：

| 属性 | 默认 | 作用 |
|------|------|------|
| compact 角色 | `system` | 摘要注入上下文时使用的角色；不支持 `tool_result` |
| 校验哈希 | 开启 | 哈希不一致时让生成失败，错误码 `COMPACT_HASH_MISMATCH` |
| 使用 Scriban 模板 | 关闭 | 打开后先把摘要按模板渲染，再作为 compact 片段注入；默认模板 `{{ summary }}` 与原行为等价 |
| Scriban 摘要模板 | `{{ summary }}` | 可额外使用 `source`、`hash`、`compressed_count`、`compressed_through_message_id`、`created_at_utc`、`anchor_message_id`；模板只改注入正文，角色/Metadata/哈希校验不变 |

其它规则：

- 没有 compact 锚点时，节点为空操作，所以可以一直放在树里。
- 锚点之后的消息、系统提示、记忆、联网搜索等非聊天片段不会被删除。
- 压缩前缀里 assistant 悬空工具调用生成的占位片段，也会随来源消息一起被移除。
- 如果关闭“校验哈希”，摘要会直接按 Metadata 使用；适合明确知道历史被手动改过、但接受旧摘要的场景。
- 打开 Scriban 后若模板渲染失败，节点返回 `TEMPLATE_RENDER_ERROR` 且不改动任何已有片段；没有摘要锚点时仍为空操作，不渲染模板。
- Metadata 损坏（例如 `text` 或 `hash` 为空、JSON 非法）会直接报错，不会悄悄退回成普通历史。

---

## 常见问题排查

| 现象 | 原因与处理 |
|------|-----------|
| 自动 compact 报 `API_UNAVAILABLE` | 当前前生成环境还没有 API；确认 `API 选择` 在它之前 |
| 应用 compact 报 `DATA_MISSING` | 历史里有摘要锚点，但没有找到 `附加聊天消息` 生成的片段；确认节点顺序 |
| 报 `COMPACT_HASH_MISMATCH` | 锚点之前的消息被编辑、删除或重新排序过；关闭哈希校验，或重新生成 compact |
| 没有发生 compact | 未达到阈值、保留的最近消息太多，或者已有摘要校验失败 |
| 后生成 compact 每轮都触发 | 把 `请求 compact` 放进条件分支，或不要放进默认每轮都会执行的后生成预设 |

更完整的实现细节见 [Pre-Generation 管线](../PreGenerationPipeline.md) 和 [后生成与渲染管线](../PostRenderPipelines.md)。
