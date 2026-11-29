# 文件系统工具

> 本文描述内置的文件系统工具集：工具清单、路径访问范围、图像读取的模型可见性，以及失败语义。
> 代码位于 `ShimmerChatBuiltin/FileSystem/`，工具集节点位于 `ShimmerChatBuiltin/ToolManage/FileSystemToolSetNode.cs`。

---

## 1. 工具清单

| 工具名 | 本地化 Key | 作用 | 关键参数 |
|--------|------------|------|----------|
| `browse_directory` | `tool.browse_directory` | 列出目录内容与大小 | `path`（必填）、`include_subdirs` |
| `read_file` | `tool.read_file` | 读取文本文件，自动识别编码；二进制只给提示 | `path`（必填） |
| `read_image` | `tool.read_image` | 读取图像并把图像附加到工具结果，供模型真正“看到” | `path`（必填） |
| `write_file` | `tool.write_file` | 写入文本文件（不存在则创建，存在则覆盖） | `path`、`content`、`encoding` |
| `edit_file` | `tool.edit_file` | 按精确字符串替换编辑文本文件 | `path`、`old_string`、`new_string`、`replace_all` |
| `file_system_overview` | `tool.file_system_overview` | 磁盘、挂载点与常用目录概览 | 无 |

`read_file` 对超过 500 KiB 的文本只返回前 500 KiB，并在结果里注明；`read_image` 的大小上限见第 3 节。

所有文件系统工具都实现 `IToolV3`：参数类型化、返回结构化 `ToolResult`、响应本轮取消令牌。
文本读写走异步 IO（`File.ReadAllBytesAsync` / `File.WriteAllTextAsync`），读取与大目录枚举在用户停止时
会抛出 `OperationCanceledException`，由执行节点中止本轮，不写伪造的工具结果。

### 文本工具的失败码

| 场景 | 错误码 |
|------|--------|
| 缺 `path` / `content`、路径非法、父目录不存在、`old_string` 不在文件里、文件是二进制、`encoding` 不在支持列表 | `TOOL_INVALID_ARGUMENTS` |
| 全局或节点访问范围拒绝 | `TOOL_ACCESS_DENIED` |
| 文件 / 目录不存在 | `TOOL_TARGET_NOT_FOUND` |
| 读取或写入 I/O 失败 | `TOOL_SERVICE_ERROR` |

`write_file` 的 `encoding` 只接受 `utf-8`、`utf-8-bom`、`utf-16-le`、`utf-16-be`（不区分大小写）；
未知取值返回 `TOOL_INVALID_ARGUMENTS`，不会静默按 utf-8 写入。

---

## 2. 路径访问范围

工具自身只读取全局配置（KVData：`Filesystem/Config`）中的 `AllowList` / `BanList`：

- `BanList` 优先；命中即拒绝。
- `AllowList` 为空表示不限制；否则路径必须命中至少一条。
- 每行一个正则表达式，匹配的是 `Path.GetFullPath` 归一化后的、`/` 分隔的路径。

文件系统工具集节点（`node.file_system_tool_set`）可以再叠加一份节点级 `AllowList` / `BanList`，
并通过 `ScopeMode` 决定与全局配置的合并方式：

| 模式 | 语义 |
|------|------|
| `Override`（默认） | 只使用节点配置 |
| `Union` | 节点或全局任一允许即可 |
| `Intersection` | 节点与全局都必须允许 |

节点只负责给带 `path` 参数的工具加作用域包装；`file_system_overview` 没有路径参数，直接加入工具列表。
包装器同时支持 `IToolV2` 与 `IToolV3`，结构化工具的图像结果、取消令牌会原样转发。

---

## 3. `read_image` 的图像语义

`read_file` 遇到二进制只会返回“Binary file detected”，模型拿不到像素。`read_image` 的职责是把图像
放进 `ToolResult.Images`，由 `PostToolCallNode` 写到 tool_result 消息的 `Message.Images`，下一轮构建请求时
再变成多模态内容块。只返回路径或 Markdown 链接不会让模型看到图像。

约束与共享规则：

- 支持格式：`image/png`、`image/jpeg`、`image/webp`、`image/gif`，来自 `ImageAttachmentRules.SupportedMimeTypes`。
- 单文件上限：`ImageAttachmentRules.MaxBytes`（20 MiB），与聊天上传、生成图像使用同一份上限。
- 格式按**文件头**识别（PNG/JPEG/GIF/WebP 魔数），不信任扩展名；扩展名是 `.png` 的文本文件会明确报错。
  识别逻辑由 `ImageMimeDetector` 统一提供，MCP、CodeAct 等其它图像入口共用同一份实现。
- 图像**落盘**到 `Data/UserUploadImage` 并以文件引用进入消息，与生成图 / MCP 图像同一条路径；
  工具结果同时给出稳定的 `/userimages/...` 链接。用户磁盘上的原文件永远不被修改。
- 落盘前的处理由工具参数 `image_processing` 决定：`auto`（默认）跟随全局上传处理设置、
  `original` 原样落盘、`budget` 用 `pixel_budget` 参数（默认 `ImageAttachmentRules.DefaultPixelBudget`）
  作为像素预算，算法与质量沿用全局设置。非法取值显式返回 `TOOL_INVALID_ARGUMENTS`，不猜测修正。
- 无图像存储的会话（如子代理虚拟环境）返回 `TOOL_CONFIG_INVALID`，不退回内联掩盖问题。
- 工具响应取消令牌；读取期间用户取消会抛 `OperationCanceledException`，由执行节点中止本轮，不写伪造结果。

### 返回值

成功时 `Content` 包含路径、MIME、大小、修改时间与保存链接，`Images` 包含一张文件引用附件：

```text
Image: D:\pics\cat.png
Type: image/png
Size: 42.31 KB
Last Modified: 2026-01-02 03:04:05
Saved as: /userimages/0001.png
The image is attached to this tool result so you can see it.
```

### 失败

| 场景 | 错误码 |
|------|--------|
| 缺 `path`、路径非法、路径是目录、空文件、超出大小上限、格式不支持、非法 `image_processing` 取值 | `TOOL_INVALID_ARGUMENTS` |
| 文件不存在 | `TOOL_TARGET_NOT_FOUND` |
| 全局/节点访问范围拒绝 | `TOOL_ACCESS_DENIED` |
| 文件读取 I/O 失败 | `TOOL_SERVICE_ERROR` |
| 会话没有图像存储 | `TOOL_CONFIG_INVALID` |
| 落盘失败或保存后无法解析显示链接 | `TOOL_OUTPUT_WRITE_FAILED` |

失败时不会附带图像；技术详情写入 `DebugOutput`，不塞进模型可见文本。

---

## 4. 启用方式

两种方式等价，均来自自动发现（`IAutoCreateToolV2`）：

1. 文件系统工具集节点：勾选“读取图像”（`prop.fs_tool_set.enable_image_read`，默认开启）。
2. 通用工具实例化节点 / 工具预设：选择 `FileSystemImageReadToolV2`。

新增/修改工具后不需要改中央注册表；本地化 Key 必须在 `Locales/` 下以 `.zh-CN.json` 与 `.en-US.json` 结尾的对应文件中补齐（同一键在两种语言都要存在）。

---

## 5. 相关文件

| 文件 | 职责 |
|------|------|
| `ShimmerChatBuiltin/FileSystem/FileSystemImageReadToolV2.cs` | `read_image` 工具与结构化结果 |
| `ShimmerChatBuiltin/FileSystem/FileSystemReadToolV2.cs` | `read_file`（异步读取 + 取消） |
| `ShimmerChatBuiltin/FileSystem/FileSystemWriteToolV2.cs` | `write_file`（编码校验 + 异步写入） |
| `ShimmerChatBuiltin/FileSystem/FileSystemEditToolV2.cs` | `edit_file`（异步读写 + 替换） |
| `ShimmerChatBuiltin/FileSystem/FileSystemBrowseToolV2.cs` | `browse_directory`（可取消的目录枚举） |
| `ShimmerChatBuiltin/FileSystem/FileSystemOverviewToolV2.cs` | `file_system_overview` |
| `ShimmerChatBuiltin/FileSystem/FileSystemConfig.cs` | 全局路径规则与 KV 读写 |
| `ShimmerChatBuiltin/ToolManage/FileSystemToolSetNode.cs` | 工具勾选与节点级作用域包装 |
| `ShimmerChatBuiltin/FileSystem/FileSystemPanel.razor` | 全局 AllowList / BanList 设置面板 |
| `ShimmerChatLib/ImageAttachmentRules.cs` | 支持格式与大小上限的唯一来源 |
| `ShimmerChatLib/ImageMimeDetector.cs` | 图像文件头识别与声明 MIME 校验的唯一来源 |
| `ShimmerChatLib/Generation/ToolResult.cs` | `ToolResult`、`ToolResult.Images` 与工具错误码 |
| `ShimmerChatBuiltin.Tests/FileSystem/*` | 图像读取、格式识别、节点作用域、文本工具取消与失败码 |
