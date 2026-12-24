# 决策模型（Decision Models）

决策模型回答**有类型的问题**并返回概率、选择或分数，不生成文本。它不是
`IChatCompletionClient`，不等同于 Structured Outputs / Function Calling，也不进入
普通聊天 API 的配置列表。本文说明 SharperLLM、ShimmerChatLib 与 Builtin 三层的契约。

---

## 1. 分层

| 层 | 内容 |
|---|---|
| SharperLLM | 决策形式接口与 DTO、`IDecisionModelClient`、两个 HTTP 客户端（OpenAI Decisions 与 System One） |
| ShimmerChatLib | `DecisionAPISetting`、`DecisionInputSource`、`IDecisionInputResolver` 与决策相关错误码 |
| ShimmerChatBuiltin | 决策模型配置和设置页、输入来源解析、三个前生成节点及自定义编辑器 |

### 1.1 SharperLLM 决策形式拆分

`SharperLLM.Decision` 不为每种形式单独定义一套客户端（否则一次请求无法批量混用问题），
而是把问题与答案按形式拆成接口：

- 问题：`IBooleanDecisionQuestion`、`IChoiceDecisionQuestion`、`IScoreDecisionQuestion`；
- 答案：`IBooleanDecisionAnswer`、`IChoiceDecisionAnswer`、`IScoreDecisionAnswer`、
  `IRefusalDecisionAnswer`；
- 客户端：`IDecisionModelClient.DecideAsync(DecisionRequest, CancellationToken)`，
  请求包含一段共享输入与多个可混合的问题，响应按请求顺序返回答案。

具体 DTO：`BooleanDecisionQuestion`、`ChoiceDecisionQuestion`、`ScoreDecisionQuestion`；
`BooleanDecisionAnswer`、`ChoiceDecisionAnswer`、`ScoreDecisionAnswer`、`RefusalDecisionAnswer`。

跨协议约束：

- 问题名非空且在一次请求内唯一；`Instructions` 非空；
- `choice` 的选项值非空且唯一；`score` 的等级标签非空且唯一；
- 答案的概率在 0..1；`score` 是 0-based 等级索引的概率加权平均值，必须同时保留分布；
- `confidence` 是可空的原样返回值，不是跨厂商可比的正确率，阈值应以原始概率为准；
- `refusal` 是单题正常答案，不是 HTTP 错误，也不是 `ArgumentException`。

### 1.2 两个内置客户端

| 客户端 | 协议 | 请求 | 响应 |
|---|---|---|---|
| `OpenAIDecisionsClient` | OpenAI Decisions | `POST` 配置的完整地址，`model` + `input` + `questions[]`（`predicate` / `choice` / `score`） | `answers[]`，可能出现单题 `refusal` |
| `SystemOneDecisionsClient` | System One | `POST` 配置的完整地址，`model` + `state` + `questions{}`（`noul` / `choice` / `score`） | `answers{}`，按问题 ID 映射 |

两个客户端都通过 `DecisionRequest` 支持一次请求混合多种形式：

- OpenAI 客户端要求 `1–400` 题、`choice` 2–255 个选项、`score` 2–10 个等级；
- System One 客户端允许 `choice` 最多 255 个、`score` 最多 10 个等级；
- 仅支持文本共享输入；图片、工具历史、`locate`、`box`、`web_grounding` 等厂商扩展不在
  当前 SharperLLM 抽象内，不会静默发送或丢弃；
- 两个客户端均**非流式**。HttpClient 超时（调用方令牌未取消）包装为
  `DecisionApiException(DecisionErrorCodes.Timeout)`；调用方取消仍抛
  `OperationCanceledException`；
- 非 2xx、传输失败、非法 JSON、缺失/多余/类型错误的答案均抛
  `DecisionApiException`，带稳定 `Code`，不会补默认值。

### 1.3 System One 传输细节

- `state` 传共享输入字符串；
- `questions` 为对象，问题 ID 为键；
- `noul` → `{"type":"noul","instructions":"..."}`；
- `choice` → `criteria` 是 `选项值 → 描述（或 null）` 的对象；
- `score` → `criteria` 是按顺序排列的等级文本数组；有描述时按 `标签 - 描述` 渲染给模型，
  但本层答案的 `Labels` 仍保留原等级标签；
- System One 的 `box` / 其它厂商扩展类型未映射，出现未知答案类型会显式失败。

OpenAI 协议的 `input` 当前也只传字符串；不复用聊天客户端的 `PromptBuilder`。

---

## 2. 配置与设置页

Builtin 的设置页「决策模型」（`DecisionSettingsPage.razor`）编辑
`DecisionApiConfig`：

| 字段 | 说明 |
|---|---|
| `Id` | 稳定 GUID，节点引用它 |
| `Name` / `Pinned` | 显示名与置顶 |
| `Protocol` | `OpenAIDecisions` 或 `SystemOne` |
| `Endpoint` | **完整** HTTP(S) 接口地址，不是 base URL |
| `Model` | 服务端模型名或部署名 |
| `ApiKey` | Bearer 密钥；可留空（本地无鉴权端点）。与聊天 API 一样以明文保存 |

存储位置是 `KVData`：space `DecisionApiSettings`，key `configs`。损坏的数据会返回明确
加载错误，不会当作空配置覆盖。节点通过 `decision_apis` 选项提供者选择配置；它与聊天
API 的 `api_configs` 完全分离。

---

## 3. 输入来源

三个节点共享 `DecisionInputSource` 的属性（在节点负载里是平铺字段）：

| 属性 | 说明 |
|---|---|
| `Mode` | `FullConversation`（完整对话）、`UserInput`（用户输入）、`CustomCode`（自定义代码） |
| `UserInputLastMessageOnly` | 仅 `UserInput` 模式有效，默认 `true` |
| `CustomCode` | 仅自定义代码模式有效；最终表达式必须返回非空 `string` |
| `CustomUsings` | 额外 using；逗号、分号或换行分隔 |
| `UseScriban` | 仅 `FullConversation` 有效；默认 `false`，旧配置仍用内置角色标签拼接 |
| `Template` | `FullConversation` 启用 Scriban 后使用的模板，默认 `{{ conversation }}` |

所有模式读取的是**本轮 `Transient.Fragments`**（当前已构建的上下文），不是原始
`Chat.Messages` 树；节点在树中的顺序决定它能看到什么。

### 3.1 `FullConversation`

按顺序输出全部片段，每个片段前加 `[user]` / `[assistant]` / `[system]` /
`[tool_result]` 角色标签，片段之间空一行。没有任何片段时失败
`DECISION_INPUT_NO_MESSAGES`。

打开 `UseScriban` 后，同一批片段改用 `Template` 渲染；可用变量：

- `conversation`：上面的旧格式完整文本；
- `fragments`：数组，元素字段 `index`（从 0 开始）、`role`（`user` / `assistant` / `system` / `tool_result`）、`content`；
- `count`：片段数量。

没有片段时仍直接失败，不渲染模板。模板解析或渲染失败返回 `TEMPLATE_RENDER_ERROR`，不会调用决策模型。`UserInput` 与 `CustomCode` 不使用 Scriban 模板。除上述专用变量外，模板还可以使用 `user`、`char`、`chat`、`agent`、`runtime_variables`、`shared_state`、`context`、`env` 等所有模板共享的执行上下文变量，详见 [Scriban 使用方法](使用方法/ScribanUsage.md)。模板属于可信扩展：可修改传入对象成员，宿主可用函数也可执行 IO；Node 编辑器与 [Prompt 模板（Scriban）](PromptTemplates.md) 中的警告不是运行时拦截。

### 3.2 `UserInput`

- `UserInputLastMessageOnly = true`：只读取最后一条片段；它必须是
  `PromptBuilder.From.user`。没有消息 → `DECISION_INPUT_NO_MESSAGES`；最后一条不是
  用户消息（例如 assistant、system、tool_result）→
  `DECISION_INPUT_LAST_MESSAGE_NOT_USER`。
- `UserInputLastMessageOnly = false`：从后向前找最后一条用户消息，可以跨过其后的
  assistant/system/tool_result 片段；没有任何用户消息 → `DECISION_INPUT_NO_USER_MESSAGE`。
- 两种取法都必须得到非空文本，否则 `DECISION_INPUT_EMPTY`。

### 3.3 `CustomCode`

执行 C# 表达式（Roslyn），结果作为共享输入。默认导入 `System`、`System.Linq`、
`System.Text`、`System.Collections.Generic`、`SharperLLM.Util`、`ShimmerChatLib`、
`ShimmerChatLib.Generation`、`ShimmerChatLib.Interface`。

脚本 globals（直接按名称使用）：

| 成员 | 含义 |
|---|---|
| `Fragments` | 本轮上下文片段 |
| `ConversationText` | 按 `FullConversation` 格式生成的文本 |
| `LastMessage` / `LastUserMessage` | 最后一条消息 / 最后一条用户消息的文本（可空） |
| `SharedState` | 本轮共享状态字典 |
| `KVData` / `Chat` / `Agent` / `Persistent` | 环境服务 |
| `Ct` | 本轮取消令牌 |

示例：`"prefix: " + LastUserMessage`。

编译失败或运行期异常 → `DECISION_INPUT_CODE_ERROR`（含完整 Details）；返回空/null →
`DECISION_INPUT_EMPTY`。**这是进程内全权限 C#，没有沙箱**，只应在可信配置中使用。

---

## 4. 前生成节点

### 4.1 决策模型多分支（`DecisionBranchNode`）

自定义编辑器（`DecisionBranchNodeEditor.razor`）配置：

- 决策模型配置；
- 输入来源；
- `Question`（choice 问题说明）；
- 可增删的分支：`BranchOptionValue`、可选描述、挂接的子节点。

运行时向模型发送一个 `choice` 问题（问题名固定为 `branch`）；选项顺序与分支顺序一致。
模型选择某个选项后**只执行该分支的预生成子节点**。未选择分支的子节点不执行；选中的
分支没有子节点时是显式成功空操作。子节点失败原样向上传播。`refusal` 返回
`DECISION_REFUSED`，未知选项返回 `SERVICE_ERROR`。

分支必须满足：至少一个选项、选项值非空且唯一、选项/描述/子节点三份列表长度一致。
任何一项不满足都在发请求前返回 `PARAM_ERROR`。

> 分支选项列表存成平行的三个列表（两个字符串列表 + 一个包装器列表），而不是
> `List<Branch>` 嵌套配置对象：节点树反序列化的类型白名单不接受自定义嵌套对象类型
> （`TypeNameHandling.Objects` 会为它们写入 `$type`）。这与 `ConfigNode.ItemsJson`
> 使用字符串保存配置项是同一个原因。

### 4.2 决策模型取 Bool 变量（`DecisionBoolVariableNode`）

自定义编辑器（`DecisionBoolVariableNodeEditor.razor`）配置：

- 决策模型配置、输入来源；
- 是/否问题 `Question`；
- `Threshold`（0..1，默认 0.5）；
- `SharedState` 变量名 `VariableName`。

运行时发送一个 `noul` / `predicate` 问题（问题名 `value`），取
`P(true)`；`SharedState[VariableName] = (P >= Threshold)`。不会把概率向上传递，也不会
把阈值判断交给模型。`refusal` → `DECISION_REFUSED`，且不写变量。

### 4.3 决策模型取 Dict 变量（`DecisionDictVariableNode`）

自定义编辑器（`DecisionDictVariableNodeEditor.razor`）配置：

- 决策模型配置、输入来源；
- `SharedState` 变量名 `VariableName`；
- 可增删的问题列表：问题键名（唯一）、形式（boolean / choice / score）、说明；
  `choice` 可增删选项（值 + 可选描述），`score` 可增删有序等级（标签 + 可选描述）。

所有问题在**一次**请求中发送（依赖前题答案的场景请拆到后续节点）。成功后
`SharedState[VariableName]` 是一个 `Dictionary<string, object>`，每个问题名对应一个
普通字典：

```json
{
  "is_refund": { "type": "boolean", "probability": 0.92 },
  "team": {
    "type": "choice", "choice": "billing", "confidence": 0.7,
    "probabilities": { "billing": 0.7, "technical": 0.3 }
  },
  "severity": {
    "type": "score", "score": 1.5, "confidence": 0.6,
    "probabilities": [0.2, 0.8], "levels": ["low", "high"]
  },
  "blocked": { "type": "refusal" }
}
```

- `boolean` 保留原始概率 double，不预阈值化；
- `choice` 的 `probabilities` 是以选项值为键的 `Dictionary<string, double>`；
- `score` 的 `probabilities` 与 `levels` 是按等级索引顺序排列的 `List`；
- `confidence` 仅在服务返回时存在；
- `refusal` 作为显式 `type: "refusal"` 项保留，不丢失也不冒充成功值。

题目 JSON 存在节点属性 `QuestionsJson` 字符串里（同样因为嵌套配置对象不能进
节点树类型白名单）。编辑器的解析错误会显示在编辑器内，运行期解析失败返回
`PARSE_ERROR`，空问题列表返回 `PARAM_ERROR`。

---

## 5. 错误码

| 错误码 | 场景 |
|---|---|
| `DECISION_INPUT_NO_MESSAGES` | 上下文中没有片段 |
| `DECISION_INPUT_LAST_MESSAGE_NOT_USER` | 只取最后一条消息，但它不是用户消息 |
| `DECISION_INPUT_NO_USER_MESSAGE` | 取最后一条用户消息，但上下文中没有用户消息 |
| `DECISION_INPUT_EMPTY` | 选中内容为空，或自定义代码返回空 |
| `DECISION_INPUT_CODE_ERROR` | 自定义代码编译或运行失败 |
| `DECISION_REFUSED` | 模型以 `refusal` 拒绝该题 |
| `CONFIG_NOT_FOUND` / `API_UNAVAILABLE` | 决策配置不存在或无效 |
| `SERVICE_ERROR` | 决策 HTTP 调用失败、响应不符合契约或答案类型不匹配 |
| `PARAM_ERROR` / `PARSE_ERROR` | 节点配置（问题、选项、阈值、题目 JSON）无效 |

所有失败都是 `NodeResult.Failure`（带 `Code` / `Message` / `Details`），不吞异常；调用方
取消继续抛 `OperationCanceledException`。

---

## 6. 测试

- `ShimmerChatLib.Tests/Decision/DecisionClientTests.cs`：两种协议的请求构造、响应解析、
  refusal、非法响应、HTTP 错误、调用方取消。
- `ShimmerChatBuiltin.Tests/Decision/DecisionInputResolverTests.cs`：完整对话、两种用户
  输入取法及其失败路径、自定义代码成功/编译失败。
- `ShimmerChatBuiltin.Tests/Decision/DecisionNodeTests.cs`：多分支选择/子节点失败/refusal/
  列表不一致、Bool 阈值与 refusal、Dict 混合问题与 refusal 保留、空问题列表。
- `ShimmerChat.Tests/NodeTreeSerializationTests.cs`：分支节点包含输入来源、选项、子节点
  的序列化往返。
