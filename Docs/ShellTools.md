# Shell 工具

> 内置 Shell 能力按具体 Shell 拆成四个独立工具：`run_cmd`、`run_windows_powershell`、
> `run_powershell`、`run_bash`。每个工具固定自己的可执行文件，**没有** `shell` 参数供模型切换。
> 代码位于 `ShimmerChatBuiltin/Shell/`，共用执行骨架 `ShellToolBase`。它们都是全权限能力，没有沙箱。

---

## 1. 工具清单

| 工具名 | 类 | 使用的 Shell | 平台 |
|--------|----|--------------|------|
| `run_cmd` | `RunCmdTool` | Windows 命令提示符 `cmd.exe /d /s /c` | 仅 Windows |
| `run_windows_powershell` | `RunWindowsPowerShellTool` | Windows PowerShell 5.1 `powershell.exe -NoLogo -NoProfile -NonInteractive -Command` | 仅 Windows |
| `run_powershell` | `RunPowerShellTool` | PowerShell 7+ `pwsh -NoLogo -NoProfile -NonInteractive -Command` | 已安装 `pwsh` 的平台 |
| `run_bash` | `RunBashTool` | `bash -c` | 已安装 `bash` 的平台 |

四个命令工具都实现 `IAutoCreateToolV2`，会被自动发现。通过以下任一方式加入本轮工具：

1. 工具管理面板的工具预设中勾选对应工具，再由前生成树的 `ToolPresetNode` 加载；
2. 通用工具实例化节点选择对应类型（如 `RunCmdTool`）。

不支持的平台（例如非 Windows 上调用 `run_cmd`）返回 `TOOL_CONFIG_INVALID`，不会回退到其它 Shell。
可执行文件不存在（例如未安装 `pwsh` / `bash`）时启动失败返回 `TOOL_SERVICE_ERROR`，并明确带上尝试的
可执行文件名称；不会悄悄换用 `powershell.exe` 或 `sh`。

每个 `ToolInstantiateNode` 只添加它选择的**一个**工具，不会自动追加其它工具；`ToolPresetNode`
也只按预设里列出的类型逐个加载。需要超时确认或终止时，必须在同一轮显式启用下面两个独立工具
（`shell_wait`、`shell_terminate` 各自实现 `IAutoCreateToolV2`，可用工具预设勾选，也可各自用一个实例化节点）：

| 工具名 | 类 | 作用 |
|--------|----|------|
| `shell_wait` | `ShellWaitTool` | 等待 `timeout_strategy=wait_for_ai` 留下的运行；需要 `run_id` 和必填 `timeout_seconds`。进程退出则返回最终退出码/输出并移除登记；仍运行则再次返回 `TOOL_TIMEOUT` 与同一个 `run_id`。 |
| `shell_terminate` | `ShellTerminateTool` | 终止指定 `run_id` 的整个进程树并返回输出；若进程已自行退出则返回最终结果。 |

这两个工具不需要（也不依赖）具体的 Shell 类型：它们只按 `run_id` 操作登记表。
只启用 Shell 命令工具而使用 `timeout_strategy=wait_for_ai` 时，模型拿到 `run_id` 后没有可用工具继续确认或终止；
因此旧预设或旧 Agent 若依赖过自动追加，需要手动勾选或实例化这两个工具。

---

## 2. 命令工具参数

四个命令工具的参数相同：

| 参数 | 必填 | 说明 |
|------|------|------|
| `command` | 是 | 原样交给对应 Shell 的命令文本。 |
| `timeout_seconds` | **是** | 模型必须提供的超时秒数（1–86400）。缺省不是“无超时”，而是 `TOOL_INVALID_ARGUMENTS`。 |
| `timeout_strategy` | 否 | 超时策略：`abort`（默认）或 `wait_for_ai`。其它取值返回 `TOOL_INVALID_ARGUMENTS`。 |
| `working_directory` | 否 | 工作目录；省略时使用宿主进程当前目录。相对路径按宿主当前目录解析，不自动创建。 |

参数缺失、空白命令、不合法的超时或策略返回 `TOOL_INVALID_ARGUMENTS`；工作目录不存在返回
`TOOL_TARGET_NOT_FOUND`。

---

## 3. 返回值

命令进程在超时前成功启动并结束，或经 `shell_wait` 确认完成后，工具返回 `Completed`，`Content` 包含：

```text
Exit code: 0

[stdout]
...

[stderr]
...
```

- **非零退出码不是工具失败**：它是命令的正常执行结果，模型会看到退出码与输出。
- stdout / stderr 各自最多保留前 64000 个字符；超出时返回结果中明确标注截断与总字符数，
  不会静默丢弃。
- 标准输入会立即关闭，避免等待输入的进程挂住。

---

## 4. 取消、超时与 AI 确认

- **调用方取消**：`CancellationToken` 触发时立即 `Process.Kill(entireProcessTree: true)` 终止整个进程树，
  等待进程退出与输出流收尾后抛出 `OperationCanceledException`。执行节点据此事后不再写
  tool_result，也不会把它当成工具错误继续下一轮。
- **超时策略 `abort`（默认）**：到期时终止整个进程树，返回 `ToolResult.Fail(TOOL_TIMEOUT, ...)`，
  `ErrorMessage` 中附带超时前已捕获的输出；不会向上抛 `OperationCanceledException`。
- **超时策略 `wait_for_ai`**：到期时**不杀进程**，继续捕获输出，返回 `TOOL_TIMEOUT` 和
  `run_id`（形如 `sh-xxxxxxxxxxxx`）以及当前已捕获的输出。随后 AI 用 `shell_wait` 继续等待，
  或用 `shell_terminate` 终止整个进程树。
  - `shell_wait` 的 `timeout_seconds` 也是必填；每次只等待给定的秒数，仍运行则保留原 `run_id`。
  - `shell_wait`/`shell_terminate` 收到不存在的 `run_id` 返回 `TOOL_TARGET_NOT_FOUND`
    （可能已经被确认、终止或应用重启清除了登记）。
  - 后台运行仍与启动它的生成令牌关联：用户停止该生成时同样会杀掉进程树。
  - 后台登记只存在于当前进程内存中，应用重启后 `run_id` 失效；未确认的后台运行最多保留 30 分钟，
    到期会被杀掉进程树，但登记保留到 AI 用 `shell_wait` 取回最终输出。
  - 并用工具 `shell_terminate` 终止时若系统拒绝杀进程或进程树未在期限内退出，返回
    `TOOL_SERVICE_ERROR` 并保留登记，AI 可重试。

其余取消/超时失败细节会写入 DebugOutput（如 `run_cmd / KillFailed`），不会假装已清干净。
进程树终止依赖操作系统的进程树枚举/终止能力；脱离了进程树、被重新挂到其他父进程的守护进程
不在保证范围内。需要更强隔离时请使用外层容器或作业对象。

---

## 5. 安全边界

四个 Shell 工具与 CodeAct 一样拥有当前用户的全部权限，可以读写文件、访问网络、启动其它程序。
它们没有路径范围检查，也不是沙箱：

- 只把需要的 Shell 工具加入可信模型/可信用户的工具预设；
- 不要在不可信生成场景中启用；需要隔离时应在操作系统、容器或独立用户层面隔离；
- 模型可以通过命令组合调用任意程序，路径访问范围配置不会约束 Shell。

---

## 6. 相关文件

| 文件 | 说明 |
|------|------|
| `ShimmerChatBuiltin/Shell/ShellToolBase.cs` | 共用执行骨架：必填超时、输出、取消杀进程树、超时策略 |
| `ShimmerChatBuiltin/Shell/RunCmdTool.cs` | `run_cmd` |
| `ShimmerChatBuiltin/Shell/RunWindowsPowerShellTool.cs` | `run_windows_powershell` |
| `ShimmerChatBuiltin/Shell/RunPowerShellTool.cs` | `run_powershell` |
| `ShimmerChatBuiltin/Shell/RunBashTool.cs` | `run_bash` |
| `ShimmerChatBuiltin/Shell/ShellWaitTool.cs` | `shell_wait`（独立工具，需显式启用） |
| `ShimmerChatBuiltin/Shell/ShellTerminateTool.cs` | `shell_terminate`（独立工具，需显式启用） |
| `ShimmerChatBuiltin/Shell/ShellBackgroundRun.cs` | 后台运行登记、等待、终止与 30 分钟存活上限 |
| `ShimmerChatBuiltin.Tests/Shell/ShellToolsTests.cs` | 四个命令工具、等待/终止工具、超时策略、确认/终止测试 |
