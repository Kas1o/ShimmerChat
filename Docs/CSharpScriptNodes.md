# 直接执行 C# 的前后生成节点

`CSharpScriptNode`（前生成）与 `PostCSharpScriptNode`（后生成）让节点树在固定位置直接执行可信的 C# 脚本。
它们面向**节点作者写死的确定性扩展代码**，不会把脚本作为工具暴露给模型；需要让模型自己写 C# 并组合调用工具时用
[CodeAct](CodeAct.md)。

> **安全警告：脚本在宿主进程内以全权限执行，没有沙箱。** 可以读写文件、访问网络、调用反射和启动进程。
> 只把这两个节点放进可信的生成树，不要让不可信用户或不可信模型决定脚本内容。需要隔离时使用进程/容器级隔离。

---

## 1. 节点与属性

| 节点 | 类 | 节点 ID | 执行时机 |
|---|---|---|---|
| 执行 C#（前生成） | `CSharpScriptNode` | `node.csharp_script` | 前生成树中的当前位置，修改本轮 `PreGenerationEnv` |
| 执行 C#（后生成） | `PostCSharpScriptNode` | `node.post_csharp_script` | 后生成树中的当前位置，修改本轮响应、对话与循环控制 |

两者共用两个属性：

| 属性 | 说明 |
|---|---|
| `Code` | 要执行的 C# 脚本。空或仅空白时返回 `PARAM_ERROR`，不会执行任何代码。 |
| `Usings` | 可选额外命名空间，用逗号、分号或换行分隔，追加到默认导入之后。 |

脚本按节点在树中的位置**顺序执行**，直接读写本轮真实环境，不存在事务、快照或自动回滚。
脚本的返回值会被忽略；需要影响管线时请修改环境成员。支持顶层 `await` 和 `using` / `await using` 声明
（由共享预处理器处理 Roslyn 顶层 using 声明限制，见 [CodeAct 的 using 说明](CodeAct.md#22-顶层-using-声明)）。

默认导入：`System`、`System.Collections.Generic`、`System.IO`、`System.Linq`、`System.Text`、
`System.Threading`、`System.Threading.Tasks`、`Newtonsoft.Json`、`ShimmerChatLib`、
`ShimmerChatLib.Generation`、`ShimmerChatLib.Interface`、`SharperLLM.Util` 与
`ShimmerChatBuiltin.CSharpScripting`。常用 BCL 程序集已引用（HTTP、正则、进程、加密、压缩、XML、并发集合等），
与 [CodeAct](CodeAct.md) 使用同一套编译选项和程序集引用。

---

## 2. 前生成脚本全局成员

脚本以 `PreGenerationScriptGlobals` 为 globals，可直接按名称使用：

| 成员 | 类型 / 语义 |
|---|---|
| `Env` | 本轮完整 `PreGenerationEnv` |
| `Transient` | 本轮 `TransientEnv`（每次生成重建） |
| `Persistent` | 跨生成 `PersistentEnv` 与服务入口 |
| `Fragments` | `Transient.Fragments` 活列表，可增删改 |
| `Tools` | `Transient.Tools` 活列表，可增删改 |
| `Api` | `Transient.API`，可读写；`APISelectNode` 之前为 `null` |
| `SharedState` | `Transient.SharedState` 活字典，可读写 |
| `Chat` / `Agent` | 当前对话 / Agent |
| `KVData` | `Persistent.KVData` |
| `Ct` | 本轮 `CancellationToken` |
| `NodeId` / `NodeName` | 当前包装器 Id / 显示名；直接调用节点而没有包装器时为 `null` |

示例：读取最后一条用户消息、追加 system 片段并写入共享状态。

```csharp
var lastUser = Fragments.LastOrDefault(f => f.From == PromptBuilder.From.user);
SharedState["user_char_count"] = lastUser?.Message.Content?.Length ?? 0;

Fragments.Add(new ContextSegment
{
    Message = new ChatMessage { Content = "由前生成 C# 节点注入的说明" },
    From = PromptBuilder.From.system
});
```

---

## 3. 后生成脚本全局成员

脚本以 `PostGenerationScriptGlobals` 为 globals：

| 成员 | 语义 |
|---|---|
| `Env` | 本轮完整 `PostGenerationEnv` |
| `Persistent` | 跨轮 `PersistentEnv` 与服务入口 |
| `ResponseText` | 本轮权威响应文本，可读写；提交时覆盖响应消息正文 |
| `ResponseMessage` | 本轮完整 `ChatMessage`；赋值等价于 `SetResponse(value)` |
| `SetResponse(message)` | 整体替换响应消息（含 `toolCalls` / `thinking` 等字段） |
| `PreFragments` | 前生成管线构建的上下文片段（只读参考） |
| `Tools` | 本轮可用工具（只读参考） |
| `SharedState` | 跨轮节点共享状态，可直接读写 |
| `CurrentMessage` | 本轮 assistant 的 `Message` 活对象，可能为 `null` |
| `MessageStore` | 消息持久化服务；`null` 表示虚拟会话，此时不要落库 |
| `RoundIndex` | 本轮序号（0-based） |
| `LoopDirective` | 循环指令，可读写；整棵后处理树执行完后由宿主应用 |
| `ToolCallsHandled` | 脚本是否已接管本轮 `toolCalls`；只有确实处理了全部调用时才可置 `true` |
| `ChatMutated` | 脚本是否改动过 `Chat`；直接写 `Chat` 时需自行置 `true` |
| `Chat` / `Agent` / `KVData` | 当前对话 / Agent / KV 存储 |
| `Ct` | 本轮 `CancellationToken` |

示例：按响应内容决定是否继续下一轮。

```csharp
if (ResponseText.Contains("需要压缩"))
{
    SharedState["compact_requested"] = true;
    LoopDirective = PostLoopDirective.Continue;
}
```

直接操作对话时优先使用 `PostChat`（负责顺序号与落库）并同步标记 `ChatMutated`；虚拟会话（`MessageStore == null`）
只修改内存，不调用存储：

```csharp
PostChat.Append(Env, new ChatMessage { Content = "脚本追加的消息" }, Sender.System);
```

> 注意：`PostToolCallNode` 负责按模型返回的 `toolCalls` 执行工具并写回 `tool_result`。
> C# 节点即使设置了 `ToolCallsHandled = true` 也不会自动执行工具调用；除非脚本自己完整处理了每个调用，
> 否则请让 `PostToolCallNode` 处理，避免宿主安全网因“有工具调用却无人处理”而强制结束循环。

---

## 4. 失败、取消与副作用

| 情况 | 行为 |
|---|---|
| `Code` 为空/仅空白 | 返回 `PARAM_ERROR`，脚本不执行。 |
| 编译失败 | 返回 `CSHARP_SCRIPT_COMPILE_ERROR`；消息包含编译诊断摘要，`Details` 含完整诊断；脚本不会开始执行。 |
| 运行期异常 | 返回 `CSHARP_SCRIPT_RUNTIME_ERROR`；消息包含异常消息，`Details` 含完整异常与堆栈。 |
| `Ct` 已取消 | 直接抛出 `OperationCanceledException`，不转成节点失败；脚本不会开始执行。 |
| 运行中 `Ct` 真正取消 | 取消按协作式传播，抛出 `OperationCanceledException`；宿主按用户停止处理。 |
| `Ct` 未取消但脚本自行抛出 `OperationCanceledException` | 当作普通运行期异常，返回 `CSHARP_SCRIPT_RUNTIME_ERROR`。 |

**取消是协作式的**：Roslyn 无法中断同步用户代码里的死循环。脚本中的长循环/等待必须自行检查
`Ct.ThrowIfCancellationRequested()` 或把 `Ct` 传给异步 API。直接调用 `Process.Start` 也不会随 `Ct` 自动终止子进程；
需要可中断的外部命令时优先调用内置 Shell 工具。

**没有回滚**：脚本运行到一半抛异常时，之前对 `Fragments`、`SharedState`、`ResponseText`、`Chat` 等真实对象的修改
仍然保留。需要原子性时，脚本应先在局部变量中计算，确认全部成功后再提交修改；关键操作失败时显式抛异常让本轮失败。

调试输出可直接写 `Persistent.DebugOutput.Write("MyScript", "Debug", "...")`。节点失败本身通过 `NodeResult.Failure` /
`PostNodeResult.Failure` 返回，不会被吞掉或静默降级。

对应错误码集中定义在 `NodeErrorCodes`：`CSharpScriptCompileError = "CSHARP_SCRIPT_COMPILE_ERROR"`、
`CSharpScriptRuntimeError = "CSHARP_SCRIPT_RUNTIME_ERROR"`；空脚本复用 `ParameterError = "PARAM_ERROR"`。
