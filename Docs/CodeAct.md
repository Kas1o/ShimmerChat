# CodeAct（C# 代码行动）

CodeAct 把“调用一个工具”升级为“写一段 C# 代码来组合调用本轮所有工具”。它由两部分组成：

- `CodeActNode`（前生成节点）：把 `CodeActToolV2` 加入本轮工具列表；
- `CodeActToolV2`（工具名 `codeact_csharp`）：用 Roslyn Scripting 执行模型给出的完整 C# 脚本。

旧的 `InvokeCSharpV2`（`EvalCsharp`）同样实现 `IToolV3`：参数错误、编译错误、运行期异常分别返回
`TOOL_INVALID_ARGUMENTS` / `TOOL_CODE_COMPILATION_ERROR` / `TOOL_CODE_EXECUTION_ERROR`，
取消令牌传给 Roslyn（协作式）。两者可以同时存在，互不影响。

---

## 1. 为什么需要专用节点

CodeAct 需要拿到**本轮生成环境** `TransientEnv`，而不是 `PersistentEnv` 里的持久数据：
工具列表（`TransientEnv.Tools`）、已构建的上下文片段（`Fragments`）、节点间共享状态
（`SharedState`）与 API 选择（`API`）都只存在于瞬态环境。
`IAutoCreateToolV2.Create(PersistentEnv)` 在构造期看不到瞬态环境，因此 CodeAct 不实现该接口，
也不能通过“实例化工具 / 工具预设”节点加载。请使用 `CodeActNode`。

节点传入的是 `Transient.Tools` 的**活列表引用**与 `TransientEnv` 本身，脚本在真正执行时才读取，因此：

- 节点放在前生成树的任意位置都可以；
- 同一轮里在 CodeAct 节点**之后**添加的工具、片段与共享状态，脚本同样能看到；
- 下一轮重建环境后会创建新的 CodeAct 工具实例，看到的是新一轮的工具与上下文。

CodeAct 工具自身不会出现在脚本的 `Tools` 列表里，避免脚本递归调用自己。

---

## 2. 脚本可用的 API

脚本以 `CodeActGlobals` 作为 globals 对象，以下成员可直接使用：

| 成员 | 说明 |
|------|------|
| `Task<string> CallAsync(string toolName, object? arguments = null)` | 调用本轮工具并返回文本结果。工具返回失败时抛 `CodeActException`，不会把错误文本当成功继续。 |
| `Task<ToolResult> CallToolAsync(string toolName, object? arguments = null)` | 同上，但返回完整 `ToolResult`（`Status` / `ErrorCode` / `Content`），失败不抛异常。 |
| `IReadOnlyList<string> Tools` | 本轮可调用的工具名（去重，不含 CodeAct 自身）。 |
| `string GetToolInfo(string toolName)` | 查看工具的名称、描述与参数声明。 |
| `IReadOnlyList<ContextSegment> Fragments` | 本轮已构建的上下文片段（见 2.1）。 |
| `IReadOnlyDictionary<string, object> SharedState` | 本轮节点间共享状态的只读视图（见 2.1）。 |
| `APISetting? Api` | 本轮选定的 API 设置；`APISelectNode` 之前为 `null`（见 2.1）。 |
| `CodeActImageBag Images` | **返回图像容器**。被调用工具的图像不会自动进入结果，需要显式 `Images.Add(result)` / `Images.Add(result.Images)` / `Images.Add(image)`；只有容器里的图像才会回传。 |
| `Task<string> AddImageAsync(string path, string? mimeType = null)` | 读取本地图像、落盘后放入 `Images` 容器，返回显示 URL。 |
| `Task<string> AddImageAsync(byte[] content, string mimeType)` | 保存内存中的图像并放入 `Images` 容器，返回显示 URL。 |
| `CancellationToken Ct` | 本轮工具调用的取消令牌；应传给异步调用，并在长循环里调用 `Ct.ThrowIfCancellationRequested()`。 |
| `PersistentEnv Env` | 持久化环境（服务入口）。 |
| `Chat Chat` / `Agent Agent` / `IKVDataService KVData` | 当前会话、Agent 与 KV 存储。 |
| `void Print(object? value)` | 写入工具输出（不写宿主控制台）。 |
| `CodeActGlobals CodeAct` | 指向自身的引用，便于脚本写成 `CodeAct.CallAsync(...)`。 |

参数规则：

- `arguments` 为普通对象（如匿名对象、字典）时序列化为 JSON；
- 为字符串时按**原始 JSON** 传入，便于脚本直接写 `CallAsync("x", """{"q":"..."}""")`；
- 非法 JSON 由目标工具按参数错误显式返回。

结果规则：

- 脚本最后一个表达式的值作为返回值；字符串原样返回，其他对象 JSON 序列化；
- 脚本最后一条表达式若是未 `await` 的 `Task`，工具会自动等待并取出结果；
- `Print` 的内容追加在返回值之后，以 `[stdout]` 标记；
- 结果文本超过 64,000 字符时显式截断并标注总长度。
- 脚本可以任意拼接/截断字符串；结果中未配对的 UTF-16 代理项会被替换为 `U+FFFD` 并写入调试输出告警。
  工具自身的截断不会切开代理对，确保返回给宿主的文本可编码为 UTF-8/BSON。

### 2.1 本轮执行上下文

`Fragments` / `SharedState` / `Api` 让脚本看到“模型这一轮实际会拿到什么”，
用于按已构建的上下文做条件分支、摘要或自检，而不是靠工具再读一遍数据库。

| 成员 | 来源 | 语义 |
|------|------|------|
| `Fragments` | `TransientEnv.Fragments` | 已按前生成树顺序构建的上下文片段（`Message` / `From` / `Metadata`）。脚本执行时管线已走完，因此这就是最终上下文，包含 CodeAct 节点之后添加的片段。 |
| `SharedState` | `TransientEnv.SharedState` | 节点间共享状态，**只读**。续写等场景会整体替换字典，因此每次访问都重新取，不会读到过期引用。需要持久化数据请用 `KVData`。 |
| `Api` | `TransientEnv.API` | 本轮选定的 API 设置；`APISelectNode` 之前为 `null`，脚本应显式处理。 |

设计约束：

- **活引用，不是快照**：构造函数保存 `TransientEnv` 引用，属性在脚本执行时读取。
  若改成构造期快照，节点顺序稍后变化就会让脚本看到过期上下文；
- **只读视图**：类型是 `IReadOnlyList` / `IReadOnlyDictionary`，脚本改写 `SharedState` 会得到
  `TOOL_CODE_COMPILATION_ERROR`。要影响本轮后续节点请用 `SetValueNode` 等节点，而不是脚本；
- **不做空上下文降级**：没有 `TransientEnv` 就没有这些属性，构造期已强制要求传入，
  因此不存在“返回空集合假装本轮没有上下文”的分支。

```csharp
// 只统计系统片段，并据此决定要不要读图
var systemFragments = Fragments.Count(f => f.From == PromptBuilder.From.system);
Print($"system fragments: {systemFragments}, total: {Fragments.Count}");

if (SharedState.TryGetValue("need_image", out var need) && need is true)
{
    var image = await CallToolAsync("read_image", new { path = "C:\\images\\a.png" });
    Images.Add(image);
}

Api?.SupportsToolCalling
```

### 2.2 顶层 using 声明

脚本顶层可以直接使用 `using var` / `await using var`（以及显式类型的 using 声明，
如 `using Stream stream = ...;`），资源会在脚本结束或提前 `return` 时释放。

Roslyn Scripting 的解析器在脚本顶层会把 `using` 开头的语句误判为 using 指令，
因此 `CodeActToolV2` 在检测到顶层 using 声明时，会把可执行语句放进一个代码块后再交给 Roslyn 编译；
没有顶层 using 声明的脚本保持原样编译。该改写路径下：

- 脚本已有的 using 指令与类型声明仍保留在块外；
- 顶层变量声明按块内局部变量处理，顶层方法按块内局部函数处理；
- 末表达式仍是脚本返回值；若末表达式是 `void` 表达式，会退回普通表达式语句（不返回值）。

---

## 3. 工具调用与图像输出


### 3.1 工具调用

被调用的工具按 `IToolV3` → `IToolV2` 的顺序分派：

- `IToolV3` 收到新的 `ToolInvocationContext`（`ToolCallId` 形如 `父调用#序号`）与本轮取消令牌；
- 旧 `IToolV2` 收到序列化后的 JSON 字符串，返回值包装成 `ToolResult`。

同一次脚本内的工具调用**串行执行**（内部信号量），避免插件工具在并发下状态互相干扰；
单次脚本最多发起 128 次嵌套工具调用，超限返回 `TOOL_CODE_EXECUTION_ERROR`。

### 3.2 图像输出：手动放入返回容器（可在节点上关闭）

节点属性 `EnableImageOutput` 默认开启。图像输出是**手动**的：被调用工具返回的
`ToolResult.Images` 不会自动进入最终结果，脚本必须显式放进 `Images` 容器。

常用写法：

```csharp
var result = await CallToolAsync("read_image", new { path = @"C:\images\a.png" });

// 需要返回就放进去；可以只挑一部分，也可以读完再决定不返回。
Images.Add(result);              // 等价于 Images.Add(result.Images)
// Images.Add(result.Images[0]); // 只挑第一张
// Images.Clear();               // 全部丢弃
```

容器能力：

| 成员 | 说明 |
|------|------|
| `Images.Add(ToolResult)` | 放入工具结果里的全部图像（失败结果也可取出其附带图像）。 |
| `Images.Add(IEnumerable<MessageImage>)` | 放入一组图像，整批先校验再写入。 |
| `Images.Add(MessageImage)` | 放入单张图像；常见于 `read_image` 等工具的返回值。 |
| `Images.Clear()` | 清空容器。 |
| `Images.Count` / `Images.Items` / `Images.Urls` | 查看数量、图像与可解析的显示地址。 |

规则：

- 内联图像（`Base64`）的显示地址为 `data:` URL；文件引用交给 `IImageAttachmentService` 解析；
- `Images.Add` 会校验 MIME 类型、图像必须有 Base64 或 FileName、内联大小不超过
  `ImageAttachmentRules.MaxBytes`，任何一项不满足都显式失败；
- `Images.Add` 搬运的是**引用**：工具产物的文件引用直接进入结果消息，指向已落盘的那一份，
  **不会产生第二次存储**。要让某份字节获得自己的文件与稳定链接时才用 `AddImageAsync`
  （它会存出一个新文件）；
- 单次结果最多 16 张图，超过上限时 `Images.Add` 直接失败（不会静默丢弃）；
- `AddImageAsync(path)` / `AddImageAsync(bytes, mimeType)` 会先落盘再放入容器，返回
  `/userimages/...` 链接；格式按文件头识别，只接受 PNG / JPEG / WebP / GIF。
  **落盘前跟随全局「上传图像处理方式」设置**（与 `read_image` 的 `auto` 语义一致）：
  处理模式下，脚本读入的超预算图像同样会被缩放压缩，CodeAct 不是绕过体积控制的入口；
  原图模式下原样落盘，与旧版一致。`Images.Add` 搬运的是被调用工具已处理过的产物，
  不经过落盘，因此不会被二次压缩；
- 图像服务不可用（如子代理虚拟会话）时，`AddImageAsync` 返回 `TOOL_CONFIG_INVALID`，不会静默内联 Base64。

关闭图像输出时：

- `Images.Add(...)` 与 `AddImageAsync(...)` 都明确返回 `TOOL_IMAGE_OUTPUT_DISABLED`；
- 脚本仍可用 `CallToolAsync(...).Images` 检查工具返回的图像，只是不能回传。

---

## 4. 取消与限制

- `Ct` 就是本轮工具调用的 `CancellationToken`；被调用工具与图像落盘都会响应它。
- 用户取消时 `CodeActToolV2` 会向上抛出 `OperationCanceledException`，执行节点据此停止本轮，不会写成工具错误。
- **取消是协作式的**：Roslyn 无法中断用户代码里的同步死循环。脚本若进行长时间计算，
  必须自行检查 `Ct`。这是代码执行的固有边界，工具描述中也已告知模型。
- 脚本里直接 `Process.Start` 的子进程同样不会因为本轮 `Ct` 被强行终止。需要可打断的外部命令时，
  优先调用对应的内置 Shell 工具（`run_cmd` / `run_windows_powershell` / `run_powershell` /
  `run_bash`，见 [ShellTools.md](ShellTools.md)）；它们会在取消时终止整个进程树，
  并只把真正的调用方取消作为 `OperationCanceledException` 上抛。
- 即使旧 CodeAct 任务在取消超时后仍然活着，它所在生成的写代际已经失效：
  再通过 `Chat` 写消息会得到 `ChatWriteConflictException`，不会覆盖新分支。
  内置消息存储的写入口也会检查当前异步流租约，所以直接调用 `Env.MessageStore` 同样会被拦住；
  但脚本仍可通过主动脱离 `ExecutionContext` 等方式绕过，不能把写代际当成安全沙箱。
- 未捕获的脚本异常、编译错误都会变成结构化 `ToolResult.Fail`（见下节），由后处理节点按
  `ContinueOnError` 决定是否继续循环。

| 错误码 | 含义 |
|--------|------|
| `TOOL_CODE_COMPILATION_ERROR` | 脚本编译失败；`Details` 带完整 Roslyn 诊断 |
| `TOOL_CODE_EXECUTION_ERROR` | 脚本运行期未处理异常，或嵌套工具调用超限 |
| `TOOL_IMAGE_OUTPUT_DISABLED` | 图像输出已关闭却调用了 `Images.Add` 或 `AddImageAsync` |
| `TOOL_CONFIG_INVALID` | 当前会话没有图像存储服务 |
| `TOOL_OUTPUT_WRITE_FAILED` | 图像落盘失败、无法解析显示 URL，或图像数量超限 |
| `TOOL_INVALID_ARGUMENTS` | 参数缺失、工具名不存在、图像格式/大小/MIME 不匹配 |

---

## 5. 安全边界

CodeAct 在宿主进程内以**全权限**执行任意 C# 代码，没有沙箱：可以读写文件、访问网络、
调用反射、创建进程。它和旧的 `EvalCsharp` 一样属于“用户明确启用的高危能力”。

- 只把 `CodeActNode` 加进可信的生成树；
- 不要对不可信模型/不可信用户开放此节点；
- 需要隔离时，应在进程/容器级别隔离，而不是期待工具内部沙箱。

同样在宿主进程内直接执行 C# 的固定脚本节点 `CSharpScriptNode` / `PostCSharpScriptNode` 也适用这条边界，
详见 [直接执行 C# 的前后生成节点](CSharpScriptNodes.md)。

---

## 6. 示例

在系统中加入一段“先搜索，再读取图片，最后汇总”的脚本：

```csharp
var search = await CallAsync("web_search", new { query = "ShimmerChat 项目介绍" });
Print(search.Substring(0, Math.Min(500, search.Length)));

var info = GetToolInfo("read_image");
Print(info);

// 工具图像不会自动返回：需要就放进容器，也可以只挑其中一张。
var imageResult = await CallToolAsync("read_image", new { path = @"C:\images\diagram.png" });
Images.Add(imageResult);

// 或者显式保存一张本地图像到容器：
// var url = await AddImageAsync(@"C:\images\diagram.png");

search.Length
```

对应的工具调用参数为：

```json
{
  "code": "var search = await CallAsync(\"web_search\", new { query = \"ShimmerChat 项目介绍\" }); ...",
  "using": "System.Net.Http"
}
```

`using` 可省略；默认已导入 `System`、`System.Collections.Generic`、`System.IO`、`System.Linq`、`System.Text`、
`System.Threading`、`System.Threading.Tasks`、`Newtonsoft.Json`、`ShimmerChatLib`、
`ShimmerChatLib.Generation`、`ShimmerChatLib.Interface`、`SharperLLM.Util` 与 `ShimmerChatBuiltin.CodeAct`。
其中 `SharperLLM.Util` 是为了让脚本能直接使用 `Fragments` 里的 `ChatMessage` / `PromptBuilder.From`。
