# 生成提供器（Generation Provider）

## 定位

生成提供器是 Agent 级的后台生成入口，用于 CRON 定时任务、聊天软件集成、外部 Hook 等
"不由用户直接点击发送"的场景。它只负责：

1. 启停自己的监听 / 调度；
2. 在需要触发时构造**初始消息**并交给宿主；
3. 声明本次生成使用的管线树覆盖（可选）。

宿主负责创建 Chat、按顺序落库消息、执行生成、维护事件运行状态。
提供器不接触 UI，也不直接调用生成管线。

---

## 1. 核心接口

```csharp
public interface IGenerationProvider
{
    Task StartAsync(ProviderRuntimeContext runtime, CancellationToken ct = default);
    Task StopAsync();
    PipelineTreeOverrides? GetPipelineOverrides() => null;
}
```

- 标记 `[ProviderInfo("provider.xxx.name", DescriptionKey = "...", Icon = "⏰")]`；
- 类型会被插件加载器自动发现，无需手工注册；
- `StartAsync` 抛异常表示启动失败（如配置非法），宿主记录 `START_ERROR` 并保留事件；
- `StopAsync` 必须可重复调用并尽快返回；
- 实现运行在后台线程，只能依赖 Singleton 生命周期的服务。

`ProviderRuntimeContext` 提供：`AgentGuid`、`Event`、`TriggerService`、
`DebugOutput`、`KVData`、`LocService`。

---

## 2. 事件配置

每个 Agent 可以挂载多个事件实例（`GenerationEvent`）。提供器中标记以下 Attribute
的公有属性就是该事件的可编辑配置，由宿主序列化到 `GenerationEvent.ConfigJson`：

| Attribute | 用途 |
|-----------|------|
| `[NodeProperty(labelKey, ...)]` | 普通配置字段（字符串、数值、布尔、枚举等） |
| `[PipelineTreeProperty(labelKey, Kind)]` | 管线树覆盖入口，值为树 JSON；`null` 表示继承 Agent |

事件配置在 `StartAsync` 之前填充。旧事件的 `ConfigJson` 缺少新增字段时，
提供器属性的初始化值生效，因此新增配置需要保持向后兼容的默认值。

---

## 3. 触发请求：初始消息由提供器构造

框架不假设"触发消息"是单条，也不假设它的发送者。提供器直接构造
`IReadOnlyList<Message>` 并调用：

```csharp
await runtime.TriggerAsync(messages, overrides: null, ct);
```

- 可为 0..N 条消息，使用不同 `sender`（`Sender.User` / `Sender.AI` / `Sender.System`）；
- 初始消息按列表顺序串成单链树，提供器不要自行设置 `ParentId` / `Children` / `ActiveChildId`；
- `overrides` 为 `null` 时，宿主回调提供器的 `GetPipelineOverrides()`；
- 返回本次生成的 Chat GUID。

宿主会创建带来源标记的新 Chat（`ProviderSource` / `SourceEventId`）、
按顺序写入初始消息并执行完整生成。

> 需要多轮对话或工具调用的场景，应通过管线树 / 后处理节点完成，
> 不要把额外逻辑塞进"预处理触发消息"。

---

## 4. 手动触发（可选）

UI 事件列表的「立即触发」通过可选接口提供，不进入核心接口：

```csharp
public interface IManualTriggerProvider
{
    IReadOnlyList<Message> CreateManualTriggerMessages();
}
```

- 未实现该接口的提供器，宿主会禁用「立即触发」按钮；
- 返回空集合表示不写入消息、直接生成；
- 返回 `null` 视为提供器违约，宿主显式报错，不会静默当成空集合。

---

## 5. 管线树覆盖

```csharp
public PipelineTreeOverrides? GetPipelineOverrides() => new()
{
    PreGenerationTreeJson = PreGenerationTreeJson,
    PostGenerationTreeJson = PostGenerationTreeJson,
    RenderModifierTreeJson = RenderModifierTreeJson
};
```

- 字段为 `null` 的树继承 Agent 配置；
- `RenderModifierTreeJson` 会随 Chat 盖印（`Chat.SourceRenderModifierTreeJson`），
  后续渲染不受事件配置修改影响；
- 定时触发与手动触发共用同一份覆盖。

---

## 6. 环境能力

Provider 来源的生成默认**没有交互能力**：预生成树里的 `ask_user` 会在构造期失败，
不会卡住调度。需要交互通道（如聊天软件）的提供器实现
`IEnvironmentCapabilityContributor` 追加能力，详见
[环境能力系统](EnvironmentCapabilities.md)。

---

## 7. 生命周期与错误

- `StartAsync` 抛异常 → 宿主记录 `START_ERROR`，事件保留；
- 单次触发失败不应中断调度：提供器自行捕获异常、写 `runtime.DebugOutput`，
  然后继续等待下一次触发；
- 事件状态 `LastTriggerTime` / `LastRunStatus` 由宿主回写；
- 每个事件最多保留 100 个生成 Chat 记录（`GeneratedChatGuids`）。

---

## 8. 示例

内置的 [CronProvider](../ShimmerChatBuiltin/Providers/CronProvider.cs) 是最小完整示例：
CRON 解析、调度循环、初始消息构造、发送角色配置与手动触发均在提供器内部完成。
