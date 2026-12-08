# 环境能力系统：未来改动（暂缓）

> 本文只记录**当前不实现**的改动。当前行为契约见 [EnvironmentCapabilities.md](EnvironmentCapabilities.md)。

## 1. 把策略扩展到其他能力

当前 `CapabilityPolicy`（`None`/`Consume`/`Passthrough`）只在 `IUserInteractionCapability` 上实现。`GenerationContextFactory.DeriveForSubAgent` 目前只派生交互能力。

未来需要：

- `IMessagePersistenceCapability`：子代理虚拟会话、后处理节点是否落库；
- `IImageAttachmentCapability`：子代理/CRON 是否可读写图像；
- 通用的 `CapabilityPolicyMap`，按契约类型分别配置；
- 通用 `Passthrough` 需要每个契约自己的 forwarding adapter，或把能力统一成 envelope；
- 持久化配置需要「能力 Id → Type」目录，插件自定义能力如何参与该目录需要单独设计。

## 2. `Consume` 的协议扩展

当前限制：

- 只支持 `subagent_call`；
- 单轮只能有一个 tool call 才能挂起；
- CodeAct 内不能挂起；
- 节点型子代理不支持 `Consume`；
- 一个会话同时只有一个 pending interaction。

未来可以：

- 支持同一轮多个挂起（批量 `interaction_id`/批量 resume）；
- CodeAct 的 continuation（脚本级暂停/恢复，工作量大）；
- 节点型子代理挂起父生成（需要宿主级 continuation，不属于当前 contained 模型）；
- `WaitingForInput` 的后台过期计时器、自动清理策略、手动取消/恢复 UI；
- 跨生成持久 resume（父生成结束后由后续生成恢复）；
- 父 Agent 的答案支持更丰富的校验/重试策略。

## 3. 工具元数据与 UI

当前能力要求由工具在 `Create` 里 `Require<T>()` 表达，构造期失败。未来可以增加：

- `[RequiresCapability(typeof(...))]` 可选元数据；
- 工具选择器/节点编辑器显示「该工具需要用户交互」；
- 按环境预览可用工具（CRON/子代理）；
- 能力调试面板：当前生成的能力集、来源、缺失原因。

## 4. 提供器与手动触发

- Provider 手动触发（UI「立即触发」）目前仍按 Provider 来源处理，默认无交互；未来可增加 `interactive` 标记。
- 提供器可注入自定义交互能力；未来可提供标准化的 provider capability 注册 API/示例。

## 5. 插件契约共享

- 跨插件共享自定义能力契约需要共享契约程序集（当前只能放 `ShimmerChatLib`）。
- 未来可引入独立的 `ShimmerChatContracts` 程序集，避免 Lib 膨胀。
- 能力契约版本化策略：只加新接口，不改旧接口；必要时 `IXxxCapabilityV2`。

## 6. 权限/沙箱

能力系统目前只表达「可用/不可用 + 实现替换」，不做权限策略。未来可把能力扩展为策略对象：

- 文件系统能力带允许根目录；
- 网络能力带域名白名单；
- CRON 只读能力；
- 子代理继承时按策略裁剪权限。

这需要把「能力是否存在」与「能力允许什么」分开建模，不能直接复用当前 `Require<T>()` 的二元语义。

## 7. 其他

- `GenerationContext` 进一步收拢 `Chat`/`Agent`/宿主服务，缩小 `PersistentEnv`；
- 能力集在调试输出中记录构造快照；
- 能力实现的资源所有权/释放策略标准化（当前由创建者登记到 `GenerationContext.Resources`）；
- 针对 `ToolResultStatus.Suspended` 的静态分析/测试辅助，防止在不可恢复的边界返回 Suspended。
