# 消息树

会话是一棵消息树。每个节点就是一个完整的 `Message`，不再有独立的 Version 对象，也没有全局
`Message.Order`。`timestamp` 只用于展示，不参与任何顺序判定。

## 模型

- `Message` 自身保存完整状态：`Content`、`Thinking`、`ToolCalls`、`ApiMessageId`、图片附件 `Images`、
  `Metadata`、`GenerationState`、带自定义参数与 provider 返回的数据等。
- `Message.Children` 是同一父节点下“下一条消息”的有序分支；`Message.ActiveChildId` 记住该父节点
  当前选中的分支。
- `Chat.RootMessageIds` 是根位置的有序分支，`Chat.ActiveRootMessageId` 是当前选中的根分支。
  问候语就是根分支；备选问候语是同级根节点。
- `Chat.Messages` 是从根沿每层 `ActiveChildId` 派生出的**活动路径**；隐藏分支不在其中，但仍然
  保留在消息存储和 `Chat.AllMessages` 里。前生成、后生成、Compact 和渲染都只读取活动路径。
- 兄弟节点是分支替代关系，不是顺序后续消息。一次生成产生的多条 `tool_result`、后生成节点连续
  追加的多条消息，都通过父子关系串成单链。

## 操作语义

- `Chat.AddMessage`：在当前活动叶子后追加子节点；空会话时创建根节点。
- `Chat.AddBranch(source, branch)`：为 `source` 创建同级空节点并选中，旧节点与原分支子树保持不变。
  界面目前只对 AI 消息暴露“重新生成”入口；模型层支持任意节点分叉。
- `Chat.SelectBranch(message)`：切换某消息在其父节点（或根）下的选中分支，并重建活动路径。
- 普通消息编辑表单提供“保存”和“保存为新分支”两个入口：保存（就地编辑）与续写只修改目标节点本身，
  不创建新节点。同一消息操作条另有“高级编辑”入口（见下），与普通编辑并存。
- `Chat.AddEditedBranch(messageStore, source, content, thinking)`：消息编辑的“保存为新分支”。
  以 `source` 为模板克隆一条新节点（新 Id，`Content`/`Thinking` 取编辑后的值，其余消息状态
  如工具调用、图片附件、Metadata 原样复制），作为同级分支追加到分支组末尾并选中；
  原节点及其子树完全不变。新分支是叶子节点（分支是替代关系，不继承 `source` 的后续子节点），
  后续消息仍留在原分支下，可通过分支导航切回。持久化失败时回滚内存中的树修改并重新抛出异常，
  由调用方返回明确失败结果。
- 高级编辑（内置界面的“高级编辑”入口，与普通编辑并存）提交 `MessageEditDraft` 完整快照：
  - `Chat.AddEditedBranch(messageStore, source, draft)` 与上面语义相同，但应用草稿中的全部可编辑字段，
    且总是分配新 Id（忽略草稿 Id）。
  - `Chat.ApplyMessageEdit(messageStore, source, draft)` 就地应用 `sender`、`timestamp`、`Content`、
    `Thinking`、`ApiMessageId`、`ToolCalls`、`Images`、`CustomProperties`、`ProviderData`、
    `GenerationMetadata`、`Metadata`。修改 `Id` 时同步重映射父节点 `Children`/`ActiveChildId`、
    根列表 `RootMessageIds`/`ActiveRootMessageId` 与子节点 `ParentId`，并把消息存储中的旧 Id 记录
    替换为新记录。树结构字段不在草稿内，保持只读。持久化失败时回滚内存与已写入的存储并重新抛出异常。
- `Chat.InsertMessageAtActiveIndex(index, message)`：在活动路径中间插入节点时，把该位置以及其后的
  分支组整体挂到新消息下；用于 Compact 锚点等场景。
- `Chat.DeleteMessage`：删除节点并把它的子节点按顺序提升到父节点，保留后续消息。
- `Chat.DeleteSubtree`：删除节点及全部后代，对应 Shift+删除。

## 持久化

- 消息存储按节点 Id 存取，不负责顺序。节点的 `ParentId`、`Children`、`ActiveChildId` 和 Chat 的
  根分支列表共同定义树结构。
- `Chat.SaveMessage` 在保存节点的同时保存父节点，保证 `Children`/`ActiveChildId` 同步落库。
  `Chat.Save` 保存根分支列表与当前选中根。
- 文本持久化要求合法 UTF-16。外部工具输出（例如脚本按 UTF-16 码元截断文本）可能留下未配对的
  代理项，LiteDB 的严格 UTF-8/BSON 编码会因此抛出 `EncoderFallbackException`。`Chat.SaveMessage`
  在落库前把这类不能编码的代理项替换为 `U+FFFD` 并记录告警；LiteDB/文件消息存储还会在序列化后的
  JSON 上再规范一次，兜底 `Metadata` 等嵌套文本。合法文本与完整代理对（emoji 等）保持原样。
- 追加消息的写入失败不能留下半成品树：`PostChat.Append` 在保存失败时回滚刚追加到内存活动路径的
  节点并重新抛出异常；`Chat.SaveMessage` 在父节点写入失败时尽力删除刚插入的子节点记录，并保留
  原始异常。这样上层即使继续收尾当前生成，也不会把未持久化的子节点引用写进父消息。
- 生成失败保留空分支节点；错误由生成层报告，消息系统不替生成层判断或删除节点。
- 树结构不变量由 `Chat.ValidateTree()` 检查：父子引用一致、无重复/丢失子节点、选中分支合法。
- 加载时若父节点的 `Children` 引用了存储中不存在的节点（例如旧版本写入中断留下的悬空引用），
  恢复逻辑会丢弃这些引用、修正 `ActiveChildId`，记录告警并把修复后的树重新落库；不会伪造缺失
  消息的内容。对话页会把“加载/校验失败”的具体原因与真正的“未找到”分开显示。

## 并发写入与写代际

取消不保证立即终止一个不响应令牌的旧生成（尤其是 CodeAct 里的同步/阻塞代码）。如果允许它
在页面重载或“重新生成”之后继续写，它持有的旧 `Chat` 快照会用旧 `Parent.Children` 覆盖新分支，
造成“子节点存在、父节点却不列出它”的孤儿。`Chat` 因此带有进程内写代际保护：

- `ChatWriteCoordinator` 按 Chat GUID 维护最新代际。`Chat.LoadAndMigrate`、`Chat.LoadAllMessages`
  每次加载都会领取新代际，使此前所有 Chat 快照失去写入权；`GenerationSessionService.StartGeneration` /
  `StartContinuation` 每次开始生成也会领取新代际。
- 只读的 `Chat.Load`（以及基于它的对话列表、`ChatSummary`、提供器来源判断等）不领取写代际，
  也不会让活跃生成失效。离开对话页浏览 Agent 的对话列表、再回到仍在生成的会话时，页面复用会话
  持有的 Chat 实例，不重新加载；因此中途退出界面不会中断后台生成。
- 每次生成在独立的异步流作用域中运行（`ChatWriteCoordinator.Enter`），携带本次生成的租约。
  即使之后同一个 `Chat` 对象被新生成或 UI 重新领取了代际，旧异步流里再调用
  `AddMessage` / `SaveMessage` / `AddBranch` / `Delete...` / `Save` 等公开写入口都会抛出
  `ChatWriteConflictException`，而不是借用新代际继续写。
- 旧生成的状态回调同样按运行隔离：每次运行有独立的取消源与“当前生成消息 Id”，
  `GenerationSession.Cancel()` 会取消所有仍登记的运行；旧运行的 `finally` / catch
  只能清理自己的句柄，不能把新运行标成不活跃、收尾新运行的消息或清除新运行的取消源。
- `StopGeneration` / `CancelPreviousGenerationAsync` 的 2 秒等待上限仍然保留（避免渲染线程被
  不响应取消的工具永久拖住）。超时后服务会立即把旧任务移出当前运行并推进该 Chat 的写代际，
  使它在恢复后、即使下一轮生成尚未开始，也无法再写入已停止的对话；同一 Chat 实例上的后续
  用户消息与新一轮生成仍持有最新代际。

该保护约束通过 `Chat` 公开写入口发生的修改，并在内置 `IMessageStoreService` 的写入口再检查一次
当前异步流租约，因此旧生成即使直接调用消息存储也会被拒绝。它只存在于当前进程：重启后旧任务随之消失。
通过 `ExecutionContext.SuppressFlow` 主动脱离异步流、直接改 KV/对话元数据，或同一数据的多进程并发写入
不在保护范围内（全权限 CodeAct 脚本仍可故意绕过，安全边界见 [CodeAct.md](CodeAct.md)）。

## 旧数据迁移

`Chat.LoadAllMessages` / `Chat.LoadAndMigrate` 会懒迁移旧格式：

- 旧 `Message` 中的多个 Version 拆成同一父节点下的同级节点；
- 当前选中的 Version 继承旧节点 Id 与原来的后续消息链，其余 Version 获得新 Id 且没有子节点；
- 旧 `Order` 用于还原父子链与兄弟顺序；旧 `Message` 级 `Images`、`Metadata`、`sender`、`timestamp`
  复制到由该消息拆出的所有同级节点；
- 迁移完成后的节点不再写出版本列表或 Order 字段；尚未迁移的旧消息在 File/LiteDB 之间复制时
  仍会保持旧格式，避免丢失非当前版本。
- 同一会话同时出现旧格式和新格式节点时拒绝猜测树结构并显式报错，不会静默修补。

Compact 无需在编辑时做额外维护：它通过 `CompactHash` 比较当前活动路径上前缀内容，发现前缀被
编辑或分支结构改变时按原有严格策略失败，由使用方决定修复或关闭校验。
