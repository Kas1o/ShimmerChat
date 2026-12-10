# 环境能力系统（Environment Capabilities）

> **状态：已实现（P0–P3）。**
>
> 本文描述当前代码的行为契约，不是设计提案。未来改动见 [EnvironmentCapabilities.Future.md](EnvironmentCapabilities.Future.md)。

## 1. 目的与范围

环境能力系统解决一个问题：**同一个工具在不同执行环境里能不能用、由谁处理它产生的效果。**

典型场景：

- 主对话的 `ask_user` 由界面等待用户回答；
- CRON 生成的 `ask_user` 必须直接失败，而不是无限等待、卡住调度；
- 子代理的 `ask_user` 可以：
  - `None`：不提供，工具构造期失败；
  - `Passthrough`：直接转发给父环境的 UI 能力；
  - `Consume`：挂起子代理，由父 Agent 回答后恢复。

范围：

- 生成环境（主对话、CRON/Provider、子代理）的能力注入与派生；
- 工具在构造期校验能力；
- 子代理 `None`/`Passthrough`/`Consume` 策略；
- `Consume` 的挂起/恢复协议。

非范围：

- 宿主级暂停/恢复整轮生成；
- 把 `KVData`、`ToolRegistry`、`Chat`、`Agent` 等核心依赖能力化；
- 进程级沙箱/权限系统；
- 能力的持久化（能力是运行时对象，不写入 Chat/KVData）。

---

## 2. 生命周期与所有权

系统区分三种生命周期：

| 生命周期 | 所有者 | 内容 | 重建时机 |
|----------|--------|------|----------|
| 宿主服务 | DI Singleton | `IKVDataService`、`IToolRegistry`、`ILocService` 等 | 进程启动 |
| 生成环境 | `GenerationContext` | 能力集、环境描述符、`GenerationResourceBag` | **一次生成构造一次** |
| 单轮状态 | `TransientEnv` | Fragments、Tools、API、SharedState | 每次 LLM 轮次 |

`PersistentEnv` 不是能力的所有者：

- `PersistentEnv.Context` 持有 `GenerationContext`；
- `PersistentEnv.Capabilities`、`PersistentEnv.Environment`、`PersistentEnv.Resources` 是只读代理；
- `PersistentEnv` 仍持有 `Chat`、`Agent` 与宿主服务引用，供节点/工具使用。

约束：

- 同一次生成的所有轮次必须复用同一个 `GenerationContext`；
- `GenerationResourceBag` 随 `GenerationContext` 存活，生成结束时由宿主释放；
- 禁止在能力集 `Build()` 之后再添加能力。

---

## 3. 核心类型

### 3.1 能力契约与能力集

能力契约是继承 `IEnvironmentCapability` 的 CLR 类型。能力按**契约类型**为 Key：

```csharp
[CapabilityInfo("user-interaction", NameKey = "capability.user_interaction")]
public interface IUserInteractionCapability : IEnvironmentCapability
{
    Task<ToolInteractionResult> RequestAsync(
        ToolInteractionRequest request, TimeSpan? timeout, CancellationToken ct);
}
```

能力集：

```csharp
public sealed class EnvironmentCapabilities
{
    public static EnvironmentCapabilities Empty { get; }
    public bool Has<T>() where T : class, IEnvironmentCapability;
    public bool Has(Type contractType);
    public bool TryGet<T>(out T? value) where T : class, IEnvironmentCapability;
    public T Require<T>() where T : class, IEnvironmentCapability;
    public IReadOnlyCollection<Type> AvailableTypes { get; }
}
```

规则：

- `Require<T>()` 在能力缺失时抛 `CapabilityUnavailableException`；
- 异常携带 `CapabilityDescriptor`（`Id`、`ContractType`、`NameKey`）；
- 能力集不可变；`EnvironmentCapabilityBuilder.Build()` 返回快照；
- 重复注册同一契约抛 `InvalidOperationException`，不允许后者覆盖前者；
- 注册时必须显式指定契约类型：`Add<IUserInteractionCapability>(impl)`。不要把实现类当 Key。

### 3.2 `GenerationContext`

```csharp
public sealed class GenerationContext
{
    public required GenerationEnvironmentDescriptor Descriptor { get; init; }
    public required EnvironmentCapabilities Capabilities { get; init; }
    public GenerationResourceBag Resources { get; }
    public static GenerationContext CreateEmpty();
}
```

`PersistentEnv` 的代理：

```csharp
public GenerationContext Context { get; init; } = GenerationContext.CreateEmpty();
public EnvironmentCapabilities Capabilities => Context.Capabilities;
public GenerationEnvironmentDescriptor Environment => Context.Descriptor;
public GenerationResourceBag Resources => Context.Resources;
```

`Context`、`Capabilities`、`Environment`、`Resources` 均标记 `JsonIgnore`，不参与序列化。

### 3.3 环境来源与 Invocation

```csharp
public readonly record struct GenerationOrigin(string Kind)
{
    public static GenerationOrigin User { get; }
    public static GenerationOrigin Provider { get; }
    public static GenerationOrigin SubAgent { get; }
    public static GenerationOrigin PostSubAgent { get; }
    public static GenerationOrigin Test { get; }
}

public sealed record GenerationEnvironmentDescriptor(
    GenerationOrigin Origin,
    Guid ChatGuid,
    Guid AgentGuid,
    string? SourceId = null,
    string? DisplayName = null);
```

`GenerationInvocation` 携带描述符、可选的能力提供器和可选已构造上下文：

```csharp
public sealed class GenerationInvocation
{
    public required GenerationEnvironmentDescriptor Descriptor { get; init; }
    public IEnvironmentCapabilityContributor? Contributor { get; init; }
    public GenerationContext? Context { get; init; }

    public static GenerationInvocation ForUser(Chat chat, Agent agent);
    public static GenerationInvocation ForProvider(
        Chat chat, Agent agent, string sourceId, string? displayName,
        IEnvironmentCapabilityContributor? contributor = null);
}
```

宿主默认能力：

```csharp
GenerationContextFactory.CreateForHost(invocation, IToolInteractionService? interactions)
```

- `Origin == User` 且 `interactions != null`：注入 `HostUiInteractionCapability`；
- 其他来源：默认不注入交互能力；
- `Contributor` 在默认能力之后追加；重复注册直接失败。

---

## 4. 工具工厂

`IToolRegistry` 增加结构化构造：

```csharp
public enum ToolCreateStatus
{
    Ok,
    TypeNotFound,
    NotAutoCreate,
    CapabilityUnavailable,
    CreateFailed
}

public sealed record ToolCreateResult(
    ToolCreateStatus Status,
    IAutoCreateToolV2? Tool = null,
    CapabilityDescriptor? MissingCapability = null,
    Exception? Error = null);
```

接口：

```csharp
ToolCreateResult TryCreateInstance(string typeName, PersistentEnv env);
ToolCreateResult TryCreateInstance(Type type, PersistentEnv env);
```

行为：

- 类型/元数据不存在 → `TypeNotFound`；
- 未实现 `IAutoCreateToolV2` → `NotAutoCreate`；
- `Create` 抛 `CapabilityUnavailableException` → `CapabilityUnavailable`，并带缺失能力描述；
- `Create` 抛其他异常、返回 `null`、签名不匹配 → `CreateFailed`，异常解包后放在 `Error`；
- 旧的 `CreateInstance` 保留，返回 `TryCreateInstance(...).Tool`。

工具声明能力要求的方式是**构造期 `Require<T>()`**：

```csharp
public static IAutoCreateToolV2 Create(PersistentEnv env)
    => new AskUserToolV2(env, env.Capabilities.Require<IUserInteractionCapability>());
```

节点行为：

- `ToolInstantiateNode`：任何失败都显式返回 `NodeResult.Failure`；能力缺失使用 `NodeErrorCodes.ToolCapabilityUnavailable`；
- `ToolPresetNode`：
  - 类型不存在：写 `DebugOutput` 后跳过（插件被移除的兼容行为）；
  - 能力缺失：节点失败，错误码 `TOOL_CAPABILITY_UNAVAILABLE`；
  - 构造失败：节点失败，错误码 `TOOL_NOT_FOUND`。

---

## 5. `ask_user`

`AskUserToolV2` 实现 `IToolV3` 与 `ISuspendableTool`。

构造：

```csharp
public static IAutoCreateToolV2 Create(PersistentEnv env)
    => new AskUserToolV2(env, env.Capabilities.Require<IUserInteractionCapability>());
```

行为：

- 没有交互能力：构造期抛 `CapabilityUnavailableException`，工具不会进入模型可见的工具列表；
- `RequestAsync` 返回 `Answered` / `Skipped` / `TimedOut`：转成 `ToolResult.Ok(result.ToModelJson())`；
- 返回 `Suspended`：转成 `ToolResult.Suspend(new ToolSuspension {...})`，由执行节点停止子代理 loop；
- `CanSuspend` 为 `true` 当且仅当注入的是 `ISuspendingInteractionCapability`。

---

## 6. 子代理策略

策略定义：

```csharp
public enum CapabilityPolicy
{
    None = 0,
    Consume = 1,
    Passthrough = 2
}
```

`SubAgentConfig.InteractionPolicy` 默认 `None`。派生入口：

```csharp
GenerationContextFactory.DeriveForSubAgent(
    GenerationContext parent,
    GenerationEnvironmentDescriptor descriptor,
    CapabilityPolicy policy,
    string sourceLabel)
```

| 策略 | 子环境能力 | 行为 |
|------|------------|------|
| `None` | 不添加 | 依赖交互能力的工具在构造期失败 |
| `Passthrough` | `ForwardingInteractionCapability(parent, sourceLabel)` | 请求在同一调用栈内转发给父环境能力；父级没有能力时构造失败 |
| `Consume` | `SuspendingInteractionCapability` | 请求返回 `Suspended`；子代理挂起，父 Agent 回答后恢复 |

### 6.1 路径限制

- `SubAgentToolV2`（`subagent_call`）支持全部三种策略；
- `SubAgentNode`、`PostSubAgentNode` 只支持 `None`/`Passthrough`；`Consume` 返回 `CAPABILITY_POLICY_UNSUPPORTED`，因为管线节点没有父 Agent 轮次；
- 同一个 `SubAgentConfig` 被节点型路径使用时，`Consume` 会在该路径显式失败。

### 6.2 `Passthrough`

`ForwardingInteractionCapability`：

- 不拥有父能力，不释放父能力；
- 在请求上追加 `SourceLabel`，多层转发用 `" / "` 连接；
- `ToolInteractionDock` 显示 `SourceLabel`。

### 6.3 `Consume`：挂起 / 父 Agent 回答 / 恢复

`Consume` 不允许实现为自动 `skip` 或固定答案。唯一语义是：

1. 子代理的 `ask_user` 返回 `Suspended`；
2. 子代理 loop 在 `ask_user` 的 tool call 上停止；
3. `subagent_call` 向父 Agent 返回普通工具结果 `status=waiting_for_input`；
4. 父 Agent 回答（或先调用 `ask_user` 问用户），再调用 `subagent_resume`；
5. `subagent_resume` 把答案写成子代理会话里 `ask_user` 的 `tool_result`，清除 pending，重新进入 loop；
6. 子代理模型看到正常的 `ask_user` 回答，继续推理。

#### 6.3.1 控制信号

```csharp
public sealed class ToolSuspension
{
    public required string ToolCallId { get; init; }
    public required string ToolName { get; init; }
    public required ToolInteractionRequest Request { get; init; }
    public TimeSpan? RequestedTimeout { get; init; }
}
```

- `ToolResultStatus.Suspended` 是控制信号，不是最终结果；
- `ToolResult.Suspension` 非空；
- 不写 tool_result、不写 Chat 消息、不交给模型；
- 只允许在支持 continuation 的子代理 loop 中消费。

后处理传播：

- `PostToolCallNode` 看到 `Suspended`：设置 `PostGenerationEnv.Suspension`，停止本轮；
- `PostSequenceNode` 在子节点返回后检查 `Suspension`，非空则不再执行后续节点；
- `PostGenerationManagerService` 返回 `PostPipelineResult { Success = true, Suspension = ... }`；
- `SubAgentLoopHost` 追加 assistant 消息后停止，设置 `Suspension`；
- `SubAgentToolV2` 保存 pending、把会话置为 `WaitingForInput`，返回 waiting 信封。

禁止用异常做挂起：后处理管理器有 catch-all，`SubAgentLoopHost` 在 postProcessor 返回后才追加 assistant 消息；异常会丢失半轮状态。

#### 6.3.2 waiting 信封

`subagent_call` 返回的 JSON：

```json
{
  "ok": true,
  "session_id": "…",
  "subagent": "researcher",
  "status": "waiting_for_input",
  "interaction_id": "…",
  "message_count": 12,
  "question": {
    "title": "Which database?",
    "message": null,
    "fields": [
      { "name": "choice", "kind": "Choice", "options": ["Postgres", "SQLite"], "required": true }
    ],
    "expires_at": null
  },
  "message": "The sub-agent is suspended. Call subagent_resume with this session_id, interaction_id and an answer. If you need the user, call ask_user first."
}
```

`subagent_resume` 参数：

| 参数 | 必填 | 说明 |
|------|------|------|
| `session_id` | 是 | `waiting_for_input` 信封里的 session_id |
| `interaction_id` | 是 | 防止旧答案恢复新问题 |
| `answer` | `answered` 时必填 | 按 `question.fields` 提交的 JSON 对象 |
| `outcome` | 否 | `answered`（默认）/ `skipped` |
| `reason` | 否 | `skipped` 时的原因 |

校验：

- 会话必须处于 `WaitingForInput`；
- `interaction_id` 必须匹配 pending；
- 父 Chat/Agent 必须与会话创建时一致；
- `answered` 必须通过字段校验（必填、选项、类型）；
- `skipped` 只能由父 Agent 显式选择；
- 已过 `expires_at`：写入 `timed_out` 结果并恢复，语义与 `ask_user` 超时一致。

#### 6.3.3 约束

- **只支持 `subagent_call`**：节点型子代理没有父 Agent 轮次；
- **单轮单工具调用**：`PostToolCallNode` 发现 `calls.Count > 1` 且存在 `ISuspendableTool { CanSuspend = true }` 时，不执行任何调用，为每个调用写 `TOOL_SUSPENSION_UNSUPPORTED` 的 tool_result，让模型拆成单调用重试；
- **CodeAct 不能挂起**：`CodeActGlobals` 收到 `Suspended` 抛 `CodeActException(TOOL_SUSPENSION_UNSUPPORTED, ...)`；
- **主流程不能挂起**：`GenerationManagerV2` 的 `MainLoopHost` 收到 `PostPipelineResult.Suspension` 时抛 `InvalidOperationException`，因为主流程没有父 Agent；
- **等待期间没有后台计时器**：`ExpiresAt` 只在 resume 时检查；父 Agent 不 resume 时会话保持 `WaitingForInput`。

#### 6.3.4 会话状态

```csharp
public enum SubAgentSessionStatus
{
    Running,
    Completed,
    Failed,
    WaitingForInput
}
```

`SubAgentSession` 持久化：

- `PendingInteraction`（`InteractionId`、`ToolCallId`、标题、字段快照、`CreatedAt`、`ExpiresAt`）；
- `SharedChatGuid`、`SharedAgentGuid`、`InteractionPolicy`，使 resume 不依赖当前节点配置。

`SubAgentSessionPanel` 增加 `Waiting for input` 筛选、徽标和 pending 问题提示。

#### 6.3.5 实时运行监视

持久状态（`SubAgentSessionStatus`）描述的是**上一次落盘的结论**，无法区分「正在跑」与
「进程退出后残留的 Running」。因此会话面板另有一层进程内的实时登记表：

- `SubAgentActivityRegistry`（`ShimmerChatBuiltin/SubAgent/Sessions/SubAgentActivityRegistry.cs`）
  登记每次执行：`SubAgentActivityRun` 在轮次开始、流式片段、工具调用、消息落盘、结束等节点推进阶段与心跳。
- **只在内存中，不持久化**：进程重启后为空。索引里残留的 `Running` 会被判为
  `Interrupted`（界面显示「无活动」），而不是继续显示「进行中」。
- 心跳超过 `StaleAfter`（45s）的运行显示「心跳停滞」；说明它可能卡住，但不会篡改数据。
- 终态（完成 / 失败 / 取消 / 等待回答 / 漏写终态）在登记表里保留 `TerminalRetention`（20s），
  让面板能显示「刚刚结束」而不必去翻列表。
- 界面状态是 `SubAgentSessionViewStatus`（`Running` / `WaitingForInput` / `Interrupted` /
  `Completed` / `Failed`），由索引条目 + 实时快照共同判定（`SubAgentSessionQuery.ResolveStatus`）。

续聊（带 `session_id` 的 `subagent_call`）现在复用旧会话时会通过
`SubAgentSessionRunScope.Append(message, markRunning: true)` 把状态重置为 `Running`：
修复了「子代理正在运行，但索引仍停在上一次的 `Completed`」的问题。

---

## 7. CRON / 生成提供器

`GenerationProviderHostService.TriggerAsync` 构造 Provider Invocation：

```csharp
var invocation = GenerationInvocation.ForProvider(
    chat, agent, evt.Id, evt.Name,
    sourceProvider as IEnvironmentCapabilityContributor);
```

- Provider 默认没有交互能力；
- 预生成树里的 `ask_user` 在构造期失败，`BuildEnvironment` 抛错，`TriggerAsync` 记录 `ERROR: ...`，不会卡住调度；
- 提供器可以实现 `IEnvironmentCapabilityContributor` 注入自定义交互能力（如聊天软件通道）；
- `Contributor.Contribute` 抛异常按本次生成失败处理并写 `DebugOutput`。

环境来源按**本次调用**判定，禁止用 `Chat.ProviderSource` 判断：提供器创建的会话可以被用户打开继续，那次生成应该是 `User` 来源。

---

## 8. 自定义能力

### 8.1 定义契约与实现

```csharp
[CapabilityInfo("sandbox.fs", NameKey = "capability.sandbox_fs")]
public interface ISandboxFileSystemCapability : IEnvironmentCapability
{
    Task<ReadOnlyMemory<byte>> ReadAsync(string path, CancellationToken ct);
}

public sealed class ReadOnlySandboxCapability(string root) : ISandboxFileSystemCapability { ... }
```

### 8.2 注入

- 宿主/测试：`EnvironmentCapabilityBuilder.Add<T>(impl)`；
- 生成提供器：实现 `IEnvironmentCapabilityContributor`；
- 子代理：`GenerationContextFactory.DeriveForSubAgent`（当前只派生交互能力；其他能力需要扩展该方法）。

### 8.3 插件 ALC 限制

- 能力契约定义在插件私有程序集：只有该插件 ALC 内的类型能识别；
- 跨插件共享契约：契约必须放在 `ShimmerChatLib`（或未来单独的共享契约程序集）；
- 能力实现可以在插件内，宿主不需要认识实现类型。

---

## 9. 错误码

| 错误码 | 位置 | 语义 |
|--------|------|------|
| `TOOL_CAPABILITY_UNAVAILABLE` | `NodeErrorCodes` | 工具在当前环境缺少必需能力 |
| `CAPABILITY_POLICY_UNSUPPORTED` | `NodeErrorCodes` | 当前路径不支持该策略（节点型子代理的 Consume） |
| `TOOL_SUSPENSION_UNSUPPORTED` | `ToolErrorCodes` | 当前边界不能挂起（多工具调用、CodeAct、非 subagent_call） |
| `CAPABILITY_UNAVAILABLE` | `SubAgentToolV2.ErrorCodes` | 子代理环境派生失败（如 Passthrough 无父能力） |
| `SESSION_WAITING_FOR_INPUT` | `SubAgentToolV2.ErrorCodes` | 会话已挂起，不能当新任务继续，必须 resume |
| `SESSION_OWNER_MISMATCH` | `SubAgentToolV2.ErrorCodes` | resume 的父会话/父 Agent 不匹配 |

---

## 10. 兼容性

- `IAutoCreateToolV2` 不变；旧工具继续可用；
- `IToolRegistry.CreateInstance` 保留，内部走 `TryCreateInstance`；
- `PersistentEnv` 的旧字段（`Interactions`、`MessageStore`、`ImageAttachments`、`VectorStore`、`Services`）保留；
- `Interactions` 只在 `User` 来源且存在 UI 能力时填充；Provider/子代理环境为 `null`，旧工具不会绕过能力集；
- `IGenerationManagerV2` 保留旧方法；新增带 `GenerationInvocation`/`GenerationContext` 的重载；
- `SubAgentConfig` 新增 `InteractionPolicy`，旧 JSON 缺省为 `None`；
- 旧子代理会话缺少新字段时，`SharedChatGuid`/`SharedAgentGuid` 默认 `true`，`InteractionPolicy` 默认 `None`。

---

## 11. 测试

已覆盖：

- 能力集 Add/TryGet/Require/重复注册/快照/自定义契约；
- `GenerationContextFactory.CreateForHost` 的 User/Provider 默认能力；
- `DeriveForSubAgent` 的 None/Passthrough/Consume；
- 工具工厂的能力缺失、构造异常、返回 null、非自动创建、类型不存在；
- `ToolInstantiateNode`/`ToolPresetNode` 的能力缺失显式失败；
- `AskUserToolV2` 构造期失败与 Suspended 结果；
- `PostToolCallNode` 的挂起、不写 tool_result、多调用拒绝、`PostSequenceNode` 停止；
- 子代理 `None`/`Passthrough`/`Consume` 能力派生；
- `subagent_call` 的 waiting 信封；
- `subagent_resume` 的非法 interaction_id、答案校验、tool_result 写入、完整恢复完成；
- `GenerationManagerV2.BuildEnvironment` 的 User/Provider 能力与旧 `Interactions` 字段。

---

## 12. 文件索引

| 领域 | 文件 |
|------|------|
| 能力契约/能力集 | `ShimmerChatLib/Generation/Capabilities/` |
| 生成上下文/Invocation | `ShimmerChatLib/Generation/Capabilities/GenerationContext.cs` |
| 工具工厂 | `ShimmerChatLib/Generation/ToolRegistry.cs`、`ToolCreateResult.cs` |
| 挂起信号 | `ShimmerChatLib/Generation/ToolSuspension.cs`、`ToolResult.cs` |
| 交互能力实现 | `ShimmerChatLib/Generation/Capabilities/IUserInteractionCapability.cs` |
| 子代理策略 | `ShimmerChatBuiltin/SubAgent/SubAgentConfig.cs`、`SubAgentToolV2.cs` |
| 子代理会话 | `ShimmerChatBuiltin/SubAgent/Sessions/` |
| 运行监视登记表 | `ShimmerChatBuiltin/SubAgent/Sessions/SubAgentActivityRegistry.cs` |
| resume 工具 | `ShimmerChatBuiltin/SubAgent/SubAgentResumeToolV2.cs` |
| 后处理挂起传播 | `ShimmerChatBuiltin/NodeBasic/PostGeneration/PostToolCallNode.cs`、`PostSequenceNode.cs` |
| 宿主环境构造 | `ShimmerChat/Singletons/GenerationManagerV2.cs`、`GenerationSessionService.cs`、`GenerationProviderHostService.cs` |
| 会话面板 | `ShimmerChatBuiltin/SubAgent/SubAgentSessionPanel.razor` |
| 交互浮层 | `ShimmerChatLib/Components/ToolInteractionDock.razor` |

---

## 13. 未来改动

见 [EnvironmentCapabilities.Future.md](EnvironmentCapabilities.Future.md)。
