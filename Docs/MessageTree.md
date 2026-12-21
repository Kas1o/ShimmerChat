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
- 生成失败保留空分支节点；错误由生成层报告，消息系统不替生成层判断或删除节点。
- 树结构不变量由 `Chat.ValidateTree()` 检查：父子引用一致、无重复/丢失子节点、选中分支合法。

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
