# ShimmerChat 插件开发指南

## 概述

ShimmerChat 支持通过外部 DLL 扩展功能。插件放在 `Plugins/` 目录下，启动时自动发现和加载。

插件可以添加：
- **插件初始化器**（PluginInitializer）— 启动时自动初始化
- **自定义工具**（Function Calling Tool）
- **自定义生成节点**（GenerationNode）
- **自定义生成提供器**（Generation Provider）— 见 [生成提供器](GenerationProviders.md)
- **消息渲染修改器**（MessageRenderModifier）
- **UI 面板**（PluginPanel）

---

## 程序集加载机制（ALC）

插件使用独立的 `AssemblyLoadContext`（`isCollectible: true`）加载，与宿主 AppDomain 隔离。

### 共享程序集（回退到默认 ALC）

以下程序集（以 `ShimmerChat` 为前缀）始终走默认 ALC，保证类型一致（`IsAssignableFrom` 正常工作）：

| 程序集 | 说明 |
|--------|------|
| `ShimmerChat*` | 所有 `ShimmerChat` 前缀的程序集（含 ShimmerChatLib）|
| `SharperLLM` | LLM API 抽象 |
| `Newtonsoft.Json` | JSON 序列化 |
| `System.*` | .NET 运行时 |
| `Microsoft.*` | ASP.NET Core |
| `netstandard` | 共享契约程序集 |

### 插件私有依赖

不在上述列表中的程序集由插件的 ALC 从插件目录解析，不同插件的依赖相互隔离。

### 加载流程

```
启动 → 枚举 Plugins/*/plugin.json
     → 每个插件创建独立 PluginLoadContext(isCollectible: true)
     → 按 manifest 的 `assembly` 字段 LoadFromAssemblyPath
     → 依赖解析时：共享程序集 → null（回退默认 ALC）
                    私有依赖 → 从插件目录加载
     → 加载后保持存活：当前版本不卸载插件，也不支持热重载
```

---

## 1. 获取开发依赖

### 方式 A：直接引用 DLL（快速开始）

从 ShimmerChat 发布包中复制 `ShimmerChatLib.dll` 和 `SharperLLM.dll`，在插件项目中直接引用。

### 方式 B：Git Clone 源码引用

```bash
git clone https://github.com/Kas1o/ShimmerChat.git
```

插件项目通过 `ProjectReference` 引用：

```xml
<ProjectReference Include="..\ShimmerChat\ShimmerChatLib\ShimmerChatLib.csproj" />
```

**注意**：插件只应引用 `ShimmerChatLib`，不要引用 `ShimmerChat` 宿主或 `ShimmerChatBuiltin`。

---

## 2. 创建插件项目

### 项目文件 (.csproj)

如果插件包含 Blazor UI 组件（面板、自定义编辑器），必须使用 **Razor 类库**：

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\ShimmerChat\ShimmerChatLib\ShimmerChatLib.csproj" />
  </ItemGroup>

  <!-- 本地化文件嵌入：WithCulture=false 防止 *.zh-CN.json 被分流到卫星程序集 -->
  <ItemGroup>
    <EmbeddedResource Include="Locales\*.json">
      <WithCulture>false</WithCulture>
      <CopyToOutputDirectory>Never</CopyToOutputDirectory>
      <CopyToPublishDirectory>Never</CopyToPublishDirectory>
    </EmbeddedResource>
  </ItemGroup>
</Project>
```

如果只包含纯逻辑（无 UI），使用普通类库即可：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  ...
</Project>
```

### plugin.json 清单

每个插件目录下必须放置 `plugin.json`：

```json
{
  "name": "MyCoolPlugin",
  "version": "1.0.0",
  "description": "一个示例插件",
  "assembly": "MyCoolPlugin.dll",
  "static": "www"
}
```

| 字段 | 必填 | 说明 |
|------|------|------|
| `name` | 是 | 插件名称，同时作为 `/pluginstatic/` 下的 URL 段 |
| `assembly` | 否 | 入口程序集文件名，相对于插件目录（纯静态插件可省略） |
| `version` | 否 | 版本号 |
| `description` | 否 | 描述 |
| `static` | 否 | 静态资源目录，相对于插件目录；声明后可通过 `/pluginstatic/{name}/...` 访问 |

### 部署

在 `.csproj` 中让 `plugin.json` 自动复制到输出目录：

```xml
<ItemGroup>
  <None Update="plugin.json">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
  </None>
</ItemGroup>
```

然后添加 Post-Build 事件，将整个输出目录复制到 Plugins：

```xml
<Target Name="DeployToPlugins" AfterTargets="Build">
  <ItemGroup>
    <OutputFiles Include="$(OutputPath)**\*" Exclude="$(OutputPath)**\*.pdb" />
  </ItemGroup>
  <RemoveDir Directories="$(SolutionDir)ShimmerChat\Plugins\MyCoolPlugin" />
  <Copy SourceFiles="@(OutputFiles)"
        DestinationFolder="$(SolutionDir)ShimmerChat\Plugins\MyCoolPlugin\%(RecursiveDir)" />
</Target>
```

部署后的目录结构：

```
ShimmerChat/
└── Plugins/
    └── MyCoolPlugin/
        ├── plugin.json
        ├── MyCoolPlugin.dll
        ├── SomeDependency.dll     ← ALC 自动解析
        └── www/                   ← static 字段指定的静态资源目录
            ├── index.html
            └── js/app.js
```

### 静态资源（static 字段）

在 `plugin.json` 中声明 `static` 字段后，插件目录下的子目录会通过 HTTP 暴露：

```
/pluginstatic/MyCoolPlugin/index.html   →  Plugins/MyCoolPlugin/www/index.html
/pluginstatic/MyCoolPlugin/js/app.js    →  Plugins/MyCoolPlugin/www/js/app.js
```

- URL 段取自 `name` 字段（只保留 ASCII 字母数字与 `- _ .`，非法时回退插件目录名）。
- 静态目录必须是插件目录的**严格子目录**，指向插件根目录或目录外路径（如 `../`）会被拒绝并记录错误。
- 目录不存在时仅禁用该插件的静态资源，插件本身照常加载。
- 纯静态插件（无程序集）允许：省略 `assembly`，只提供 `name` + `static`。
- 两个插件使用相同的 `name` 时，后者的静态资源被跳过（记录错误）。

静态文件需要在构建时复制到插件目录，在 `.csproj` 中配置：

```xml
<ItemGroup>
  <Content Include="www\**">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    <CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>
  </Content>
</ItemGroup>
```

> 提示：`UseStaticFiles` 默认不提供默认文档。若想让 `/pluginstatic/MyCoolPlugin/` 直接返回 `index.html`，需在插件页面中用 JS 重定向，或在插件初始化器里另行处理。

---

## 3. 插件初始化 (IPluginInitializer)

### 概述

插件可以实现 `IPluginInitializer` 接口，在应用启动时自动执行初始化逻辑。宿主通过 `IPluginLoaderService.InitializePluginsAsync()` 扫描所有实现并依次调用。

```csharp
using ShimmerChatLib.Interface;

public class MyPluginInitializer : IPluginInitializer
{
    private readonly IKVDataService _kvData;

    public MyPluginInitializer(IKVDataService kvData)
    {
        _kvData = kvData;
    }

    public Task InitializeAsync()
    {
        // 确保默认配置存在
        if (string.IsNullOrEmpty(_kvData.Read("MyPlugin", "config")))
        {
            _kvData.Write("MyPlugin", "config", "{}");
        }
        return Task.CompletedTask;
    }
}
```

### 初始化时机

初始化在 `app.Build()` 之后、`app.Run()` 之前执行：

```
启动 → DI 容器构建 → 数据迁移 → 插件加载与初始化 → 中间件配置 → 开始监听请求
```

插件程序集在首次解析 `IPluginLoaderService` 时加载，因此加载与初始化都发生在 `app.Build()` 之后、`app.Run()` 之前。

此时所有单例服务（`IKVDataService`、`IToolRegistry` 等）已可用，但尚未处理任何 HTTP 请求。

### 适合做什么

| 场景 | 示例 |
|------|------|
| 写入默认 KVData | 确保默认工具预设存在（`IsDefault = true`） |
| 创建必需的目录/文件 | 插件的工作目录、默认配置文件 |
| 注册初始数据 | 首次启动才需要写入的默认值 |

### 不适合做什么

| 场景 | 原因 |
|------|------|
| 耗时操作（网络请求、大文件 I/O） | 会阻塞启动，延长启动时间 |
| 依赖用户输入的操作 | 此时还没有用户会话 |
| 依赖 Scoped / Transient 服务 | DI 根容器中只有 Singleton 可用 |
| 修改其他插件的数据 | 违反插件隔离原则 |

### 默认预设的推荐做法

对于需要在启动时创建的默认预设（如工具预设、配置预设等）：

- **首次创建，后续由用户编辑**：初始化器仅在预设不存在时创建默认值，不会覆盖用户的后续修改。
- **使用 GUID + IsDefault 标记**：预设通过 GUID 标识，`IsDefault` 标记唯一默认预设。生成节点通过 `IsDefault` 查找，与名称解耦。
- **统一列表存储**：所有预设序列化为一个 `List<T>` 存入 KVData，避免以名称为键的散落存储。

参考 `ShimmerChatBuiltin/Misc/DefaultToolPresetInitializer.cs`：检查预设列表中是否已有 `IsDefault = true` 的项，没有则创建一个空的默认预设。

### 依赖注入

初始化器通过 `ActivatorUtilities.CreateInstance` 创建，支持构造函数注入。可用的服务：

- `IKVDataService` — 读写插件数据
- `IToolRegistry` — 查询可用工具
- 其他已注册的 Singleton 服务

> 不要在初始化器中注入 Scoped 或 Transient 服务，会导致生命周期异常。

---

## 4. 自定义工具

### 接口代次

| 接口 | 状态 | 能力 |
|------|------|------|
| `IToolV3` | **新工具一律实现** | 类型化参数（`ToolInvocationContext`）、结构化结果（`ToolResult`）、本轮取消令牌 |
| `IToolV2` | 兼容保留 | 只有字符串入口，拿不到取消令牌；执行节点把返回值包装成 `ToolResult.Ok` 后行为不变 |
| `IAutoCreateToolV2` | 自动发现 | 继承 `IToolV2`；再实现 `IToolV3` 即可，无需新的注册表或元数据 |

执行节点（`PostToolCallNode`、CodeAct 的嵌套调用、文件系统作用域包装器）按 `IToolV3` → `IToolV2` 分派。
`IToolV3` 的旧入口有默认实现，会抛 `NotSupportedException`——**不要**通过 `IToolV2.ExecuteAsync(string)` 调用新工具。
内置工具现已全部实现 `IToolV3`（`CodeActToolV2` 与文件系统作用域包装器为了兼容仍同时声明两个接口）。

### 方式 A：自动创建工具（IAutoCreateToolV2 + IToolV3）

推荐用于无外部构造依赖的工具。实现后会自动出现在工具类型选择器中（元数据由 `ToolRegistry` 扫描）；
仍需由工具节点（如 `ToolInstantiateNode`、工具预设节点）把实例加入本轮 `Transient.Tools`。

```csharp
using ShimmerChatLib.Generation;
using SharperLLM.FunctionCalling;

public class MyTool : IAutoCreateToolV2, IToolV3
{
    // ========== static abstract 元数据 ==========
    public static string NameKey => "tool.my_tool";
    public static string DescriptionKey => "tool.my_tool.desc";
    public static string[] CategoryKeys => ["category.utility"];

    public static IAutoCreateToolV2 Create(PersistentEnv env)
    {
        // env 提供 KVData、ChatGuid、AgentGuid 等持久化服务
        return new MyTool(env.KVData);
    }

    // ========== 实例成员 ==========
    private readonly IKVDataService _kvData;

    private MyTool(IKVDataService kvData) => _kvData = kvData;

    // 无参构造供反序列化 / 扫描使用
    public MyTool() { }

    public Tool GetDefinition()
    {
        return new Tool
        {
            name = "my_tool",
            description = "执行自定义操作",
            parameters =
            [
                (new ToolParameter
                {
                    name = "input",
                    type = ParameterType.String,
                    description = "输入文本"
                }, true)
            ]
        };
    }

    public async Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
    {
        // 关键：先响应取消；异步调用一律把 ct 传下去
        ct.ThrowIfCancellationRequested();

        if (!context.TryGetArguments<MyArgs>(out var args, out var error) || args == null)
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments, error ?? "Invalid arguments.");

        if (string.IsNullOrWhiteSpace(args.input))
            return ToolResult.Fail(ToolErrorCodes.InvalidArguments, "'input' is required.");

        var response = await SomeService.CallAsync(args.input, ct);
        return ToolResult.Ok($"处理完成: {response}");
    }

    private sealed class MyArgs
    {
        public string? input { get; set; }
    }
}
```

### 工具错误、取消与交互契约

| 情形 | 返回 |
|------|------|
| 参数缺失 / JSON 无法解析 / 类型不符 | `ToolResult.Fail(ToolErrorCodes.InvalidArguments, ...)` |
| 目标不存在（文件、按 Id 寻址的对象） | `ToolResult.Fail(ToolErrorCodes.TargetNotFound, ...)` |
| 访问策略拒绝 | `ToolResult.Fail(ToolErrorCodes.AccessDenied, ...)` |
| 配置缺失 / 非法 | `ToolResult.Fail(ToolErrorCodes.ConfigInvalid, ..., details)` |
| 外部服务失败 | `ToolResult.Fail(ToolErrorCodes.ServiceError, ..., details)` |
| 用户 / 宿主取消（`ct` 真取消） | **抛 `OperationCanceledException`** |
| 工具内部超时（`ct` 未取消） | 预期失败返回 `ServiceError`；抛出时执行节点按超时处理 |

- **取消必须贯穿**：HTTP 请求、文件 IO、脚本执行、`Task.Delay` 都传 `ct`；等待用户输入只能用
  `env.Capabilities.Require<IUserInteractionCapability>().RequestAsync(request, timeout, ct)`，
  禁止裸 `await tcs.Task`，否则整个对话在本轮内无法停止。
- **能力在构造期检查**：需要用户输入的自动创建工具必须在 `Create(PersistentEnv)` 里
  `Require<IUserInteractionCapability>()`；能力缺失时工具不会被创建，执行节点返回
  `TOOL_CAPABILITY_UNAVAILABLE`。不要先构造工具、等到 `ExecuteAsync` 再判空。
- **不要**把取消吞成失败：`catch (OperationCanceledException) { return ToolResult.Fail(...) }` 会让
  用户按了停止后仍继续下一轮。需要区分"内部超时"时用
  `catch (OperationCanceledException) when (!ct.IsCancellationRequested)`。
- 旧工具如果仍读 `env.Interactions`：该字段只在主对话（`GenerationOrigin.User`）且存在 UI 能力时填充；
  子代理/Provider 环境为 `null`。新工具必须使用能力集，不要依赖这个兼容字段。
- `Consume` 子代理的交互会返回 `ToolResultStatus.Suspended`；只有实现 `ISuspendableTool` 且
  `CanSuspend=true` 的工具可以返回它。CodeAct 脚本内不能挂起，执行节点会转成
  `TOOL_SUSPENSION_UNSUPPORTED`。
- 工具只产出数据与结果，不在工具里拼接给模型看的提示词文本（提示词属于节点/片段）。
- 预期内的失败是**返回值**；只有编程错误、宿主契约被破坏才抛异常。`continueOnToolError=true`
  时执行节点会把异常转成 `[Tool error]` 文本，**并写入 DebugOutput**。

### 方式 B：手动创建工具（专用节点实例化）

用于需要特殊构造参数、或只能由 Agent 树中的专用节点带上下文创建的实例。
实现 `IToolV3`，再写一个 `IPreGenerationNode`，在 `ExecuteAsync` 中创建实例并加入
`context.Env.Transient.Tools`（同一次生成内需要共享状态的，先查找已有实例再复用）。

参见 `SubAgentToolV2` + `SubAgentToolNode` 的组合模式：工具本身不是 `IAutoCreateToolV2`，
由节点把配置注册进去，工具实例在多轮之间共享。

### 环境能力与自定义能力

能力契约继承 `IEnvironmentCapability`，用 `[CapabilityInfo("stable.id", NameKey = "...")]` 标注稳定标识：

```csharp
[CapabilityInfo("my-plugin.sandbox", NameKey = "capability.my_sandbox")]
public interface IMySandboxCapability : IEnvironmentCapability
{
    Task<ReadOnlyMemory<byte>> ReadAsync(string path, CancellationToken ct);
}
```

- 自动创建工具在 `Create` 里 `env.Capabilities.Require<IMySandboxCapability>()`；缺失即构造失败。
- 宿主/测试通过 `EnvironmentCapabilityBuilder.Add<IMySandboxCapability>(impl)` 注入。
- 生成提供器实现 `IEnvironmentCapabilityContributor`，在 `Contribute` 中追加能力。
- 子代理当前只派生 `IUserInteractionCapability`；其他能力需要扩展 `GenerationContextFactory.DeriveForSubAgent`。
- 能力契约放在插件私有程序集时，只有该插件 ALC 内的类型能识别；跨插件共享契约必须放
  `ShimmerChatLib`（或未来的共享契约程序集）。
- 详细契约见 [环境能力系统](EnvironmentCapabilities.md)。

---

## 5. 自定义生成节点

> **详见 [节点编辑器系统](NodeEditorSystem.md)** — 节点实现、属性编辑器、容器子列表、拖拽排序、自定义编辑器、上下文对象等完整文档。

### 快速示例

```csharp
using ShimmerChatLib.Generation;
using SharperLLM.Util;

[NodeInfo("node.my_fragment", Icon = "✦", Color = "#9060e0",
    CategoryKeys = ["category.content"])]
public class MyFragmentNode : IPreGenerationNode
{
    [NodeProperty("prop.my_fragment.text", HintKey = "prop.my_fragment.text.hint", Order = 0)]
    public string Text { get; set; } = "";

    public Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
    {
        context.Env.Transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = Text },
            From = PromptBuilder.From.system
        });
        return Task.FromResult(NodeResult.SuccessResult());
    }
}
```

### 核心概念速览

| 概念 | 说明 |
|------|------|
| `IPreGenerationNode` | 业务节点接口：`ExecuteAsync`（Id/名称/展开状态由包装器持有） |
| `[NodeInfo]` | 类级元数据：标签 Key、图标、颜色、分类 |
| `[NodeProperty]` | 属性级元数据：标签 Key、提示、排序。支持 string / int / long / float / double / bool / enum；其余类型在表单中显式只读展示 |
| `[NodeEditor(typeof(...))]` | 指定自定义 Blazor 编辑器组件 |
| `List<PreGenerationNodeWrapper>` | 标记 `[NodeProperty]` 后生成子节点列表 UI，支持拖拽排序 |
| `PreGenerationNodeWrapper` (单个) | 标记 `[NodeProperty]` 后生成单节点槽 UI |
| `DropStrip` | 可复用放置条组件，自定义编辑器用它来支持拖放 |
| `TreeDragContext` | 级联共享的拖拽状态，自动流入所有子组件 |

### 关键上下文对象速览

```csharp
// context.Env.Persistent — 跨生成持久化
KVData        // IKVDataService  键值存储
ChatGuid      // Guid            当前对话
AgentGuid     // Guid            当前 Agent
ToolRegistry  // IToolRegistry   工具注册表
Serializer    // IPreGenerationNodeSerializer

// context.Env.Transient — 每次生成重建
Fragments     // List<ContextSegment>  要发送给 LLM 的上下文
Tools         // List<IToolV2>         可用工具
API           // APISetting?           API 配置
SharedState   // Dictionary<string, object>  跨节点共享状态
```

---

## 6. 自定义消息渲染修改器（已废弃）

> **⚠️ 已废弃**：`IMessageRenderModifier` 已被标记为 `[Obsolete("Replaced by IRenderModifierNode pipeline")]`，宿主不再发现或执行这类修改器。新项目应使用 Render Modifier 管线（`IRenderModifierNode` + `RenderSequenceNode`）替代。详见 [Post-Generation & Render Modifier 管线](PostRenderPipelines.md)。

---

## 7. UI 面板

### 基本面板（Settings 位置）

```razor
@using ShimmerChatLib.Panel

@attribute [PluginPanelAttribute("panel.my_panel", "panel.my_panel.desc")]

<div class="my-panel">
    <h3>我的面板</h3>
    <p>这是一个自定义设置面板</p>
</div>
```

默认情况下，宿主页（`/pluginpanel/{name}`）会在面板外渲染标题与卡片外壳。
如果面板自带 Config UI 固定操作面板（`ConfigShell Flush="true"` 或手写 `cfg-page-main` 根元素，
契约见 `Docs/ConfigUI.md`），应声明 `Flush = true`，宿主将去掉外层标题与卡片，
让面板操作栏无缝铺满内容区（同生成管理器），避免出现双标题：

```razor
@attribute [PluginPanelAttribute("panel.my_panel", "panel.my_panel.desc", Flush = true)]
```

### Agent 级面板

```razor
@attribute [PluginPanelAttribute("panel.my_agent_panel", "panel.my_agent_panel.desc",
    PanelDisplayPlace.Agent)]
@* 自动注入 AgentGuid, EventHandlerReg, PanelContext *@

@code {
    [Parameter] public Guid AgentGuid { get; set; }
    [Parameter] public Action<IChatPanelEventHandler>? EventHandlerReg { get; set; }

    // 宿主契约基类（不传页面实例）
    [Parameter] public AgentPanelContext? PanelContext { get; set; }
}
```

#### AgentPanelContext 的两种宿主

「Agent 作用域」有两个语义不同的宿主，差异**在类型层面**表达，不用 null 字段当哨兵值：

| 类型 | 宿主 | 独有成员 |
|------|------|----------|
| `LiveAgentPanelContext` | Agent 编辑器（`AgentPage`） | `Agent`（活对象）、`ChatGuids` |
| `SubAgentPanelContext`（内置插件定义） | 子代理配置编辑器 | `Config`（`SubAgentConfig`） |

公共成员（定义在抽象基类 `AgentPanelContext` 上）：

| 成员 | 说明 |
|------|------|
| `TargetGuid` | 当前编辑目标的 Guid |
| `MessageStore` | `IMessageStoreService` |
| `Draft` / `DraftKey` / `DraftStore` | 按编辑目标缓存的输入草稿 |
| `RequestRefreshAsync()` | 请求宿主重绘 |
| `RegisterEventHandler(handler)` | 等价 `EventHandlerReg` |

需要 Agent 实体的面板应对 `LiveAgentPanelContext` 做类型判断：

```csharp
if (PanelContext is LiveAgentPanelContext live)
{
    var agent = live.Agent;   // 与页面同一实例
}
```

> 需要**对话对象**的面板不应放在 Agent 作用域：Agent 配置页没有当前对话。
> 这类面板应使用 `ChatPanelContext` 并注册为 `PanelDisplayPlace.Chat`。

> **参数必须声明**：宿主必然传入 `PanelContext` / `EventHandlerReg`，
> `DynamicComponent` 在缺少已声明参数时会抛异常，因此每个面板都必须声明这些 `[Parameter]`。

### 对话级面板

```razor
@attribute [PluginPanelAttribute("panel.my_chat_panel", "panel.my_chat_panel.desc",
    PanelDisplayPlace.Chat)]
@* 自动注入 ChatGuid, AgentGuid, EventHandlerReg, PanelContext *@

@code {
    [Parameter] public Guid ChatGuid { get; set; }
    [Parameter] public Guid AgentGuid { get; set; }
    [Parameter] public Action<IChatPanelEventHandler> EventHandlerReg { get; set; } = null!;

    // 推荐：活对象 + 页面能力契约（不传页面实例）
    [Parameter] public ChatPanelContext? PanelContext { get; set; }
}
```

#### ChatPanelContext（推荐的宿主访问方式）

宿主页面只向内暴露 `ChatPanelContext` 这一份契约，**不会把页面对象引用交给插件**。
其中 `Chat` / `Agent` 是页面正在使用的**同一实例**（不是快照），因此读写即时可见，
不会出现「面板数据与页面不同步」的问题。

| 成员 | 说明 |
|------|------|
| `Chat` / `Agent` | 当前对话与 Agent 活对象 |
| `MessageStore` | `IMessageStoreService`，面板自行增删消息时使用 |
| `Draft` / `DraftKey` / `DraftStore` | 由宿主按对话缓存的输入草稿，折叠或切回不丢失 |
| `IsGenerating()` | 页面是否存在活跃生成 |
| `RequestRefreshAsync()` | 请求宿主重绘界面 |
| `SendUserMessageAsync(text)` / `SendAsync(text)` | 面板内直接发送消息并启动生成 |
| `InsertIntoInputAsync(text, append)` | 写入聊天主输入框（不发送） |
| `RegisterEventHandler(handler)` | 等价 `EventHandlerReg` |

`IChatPanelEventHandler` 的方法都有默认空实现，新面板只需覆写关心的事件；
另有 `SendUserMessageFromPanelAsync` 与 `InsertIntoInputAsync` 两个可选能力。

### PanelDisplayPlace 对照

| 值 | 位置 | 注入参数 |
|----|------|---------|
| `Settings` | 全局设置页 | 无额外参数 |
| `Agent` | Agent 编辑页 / 子代理配置编辑器 | `AgentGuid`, `EventHandlerReg`, `PanelContext`(`AgentPanelContext`) |
| `Chat` | 聊天页侧栏 | `ChatGuid`, `AgentGuid`, `EventHandlerReg`, `PanelContext`(`ChatPanelContext`) |

> 关于「面板内输入并直接发送」的完整实现示例，见 [MCP 集成](McpIntegration.md) 中的 `McpChatPanel`。

### 对话界面（IChatView）

面板挂在聊天页的侧栏，而**对话界面**替换的是聊天页的消息区与输入区本身。
实现 `IChatView` 的组件会在插件加载时被自动发现，可作为**对话界面配置文件**的基底；
Agent 设置页只选择配置文件（`Agent.ChatViewProfileId`，为空使用默认配置文件）。
每个可用的对话界面必须在 `[ChatView]` 上同时声明 `ConfigType`（实现 `IChatViewConfig`）
与 `EditorType`（继承 `ChatViewConfigEditorBase`），宿主据此保存 / 编辑强类型选项。
完整设计见 [对话界面配置文件系统](ChatViewSystem.md)。

1. 配置类型：随配置文件以 JSON 持久化，必须实现 `IChatViewConfig` 且有无参构造函数。

```csharp
public sealed class MyViewConfig : IChatViewConfig
{
    public bool Compact { get; set; }
}
```

2. 配置编辑器：宿主传入 `Config` / `OnConfigChanged`，每次修改后回传完整配置。

```razor
@inherits ChatViewConfigEditorBase
@inject ILocService Loc
@{
    var config = TypedConfig<MyViewConfig>();
}
<label>
    <input type="checkbox" checked="@config.Compact" @onchange="OnCompactChanged" />
    @Loc["chatview.my.compact"]
</label>
@code {
    private async Task OnCompactChanged(ChangeEventArgs e)
    {
        TypedConfig<MyViewConfig>().Compact = e.Value is true;
        await NotifyConfigChangedAsync();
    }
}
```

3. 对话界面：在 `[ChatView]` 上声明基底 Id、配置类型与编辑器类型。

```razor
@implements IChatView
@attribute [ChatView("my.view", "chatview.my", DescriptionKey = "chatview.my.desc",
    ConfigType = typeof(MyViewConfig), EditorType = typeof(MyViewConfigEditor))]

@* 宿主只注入 Context 一个参数；推荐复用内置外壳（顶栏及对话标题重命名、消息区、输入区、滚动跟随、图像点选 / 拖入 / 粘贴） *@
<ChatViewShell ViewContext="Context">
    @{ var config = Context.GetConfig<MyViewConfig>(); }
    @foreach (var message in Context.Messages)
    {
        @* 自己的消息渲染 *@
    }
</ChatViewShell>

@code {
    [Parameter] public ChatViewContext Context { get; set; } = default!;
}
```

`ChatViewContext` 提供活对象与宿主能力（不传页面实例）：

| 成员 | 说明 |
|------|------|
| `Chat` / `Agent` / `Messages` | 与宿主同一实例的活对象；`Messages` 是当前活动路径，完整树用 `Chat.AllMessages` |
| `Profile` / `Config` | 当前生效的配置文件（含 Id / Name / BaseViewId）与按 `ConfigType` 反序列化出的强类型配置；`GetConfig<TConfig>()` 按类型取得配置，类型不符显式抛出 |
| `GetSiblingMessages` / `GetSiblingIndex` | 同父分支组与当前消息在其中的位置（分支导航） |
| `SelectBranchAsync(message)` | 切换到指定同级分支，重建活动路径并持久化 |
| `SaveEditAsBranchAsync(message, content, thinking)` | 可选：把编辑后的正文与思考保存为新的同级分支（版本）并选中，原消息不变；返回 `MessageEditResult`（含集中定义的错误码），失败时界面必须提示用户。为 `null` 时界面不显示该入口 |
| `SaveAdvancedEditAsync(message, draft, saveAsNewBranch)` | 可选：高级编辑，提交 `MessageEditDraft` 完整快照（图像、ToolCalls、Id、Metadata、CustomProperties、ProviderData、GenerationMetadata 等）。`true` 时创建新的同级分支并分配新 Id，`false` 时就地更新（可改 Id 并重映射树引用与消息存储）。返回 `MessageEditResult`；为 `null` 时界面不显示“高级编辑”入口 |
| `IsGenerating()` / `GenerationPhase()` | 生成状态（每次读取取宿主实时值） |
| `SendAsync(text)` / `SendWithImagesAsync(text, images)` | 发送消息（启动生成）；带图版本接收已持久化的 `MessageImage` 附件列表，文本可为空 |
| `StopGenerationAsync()` | 停止生成 |
| `DeleteMessageAsync` / `DeleteMessagesFromAsync` | 删除单条并提升子节点 / 删除该节点及全部后代分支（Shift+删除） |
| `DeleteMessagesAsync` | 可选：整块删除一组消息（聚合回合）；未提供时界面逐条调用 `DeleteMessageAsync` 回退 |
| `RegenerateFromAsync` / `ContinueFromAsync` | 重新生成 / 续写 |
| `RenameAsync(name)` | 重命名当前对话并持久化；名称去除首尾空白后为空时返回 `false`（原标题不变），由界面提示用户 |
| `MarkDirty()` / `RequestRefreshAsync()` | 持久化 / 请求宿主重绘 |
| `NavigateBackAsync()` | 返回 Agent 页面 |
| `ScrollToBottomRequested` | 宿主请求滚动到底部（是否顺从用户滚动由界面决定） |
| `InputInsertHandler` | 供面板 `InsertIntoInputAsync` 写入输入框，由界面登记 |

注意：

- 组件必须声明 `[Parameter] ChatViewContext Context`，且不要声明其它 `[Parameter]`——宿主只传这一个。
- `Id` 是持久化标识，已发布的界面不要修改它；配置文件通过 `BaseViewId` 引用它，重命名组件类型不影响它。
- 声明 `IsDefault = true` 的界面会成为首次创建默认配置文件时的基底（仅应有一个）。
- `ConfigType` / `EditorType` 必须成对声明；配置类型必须是实现 `IChatViewConfig` 且有公共无参构造函数的非抽象类，编辑器必须继承 `ChatViewConfigEditorBase` 且非抽象。只声明一个或类型非法会在扫描时记录错误并跳过该界面。二者都缺省的旧插件界面为兼容仍会加载，但以只读空配置（`EmptyChatViewConfig` + `EmptyChatViewConfigEditor`）运行并记录告警。
- Agent 引用的配置文件不存在、基底界面 `Id` 未注册（例如插件被移除）或配置 JSON 非法时，宿主会显式回退到默认配置文件 / 默认配置，在聊天页显示警告并记录日志；不会静默当成成功。
- 消息的 Markdown→HTML 渲染仍走 `IMessageDisplayService`（可注入），与渲染修改管线保持独立。
- 复用 `ChatViewShell` 时，消息正文（`.chat-msg-body`）内的图片会等比缩放到气泡宽度以内，超宽表格与行间公式在各自容器里横向滚动；渲染管线产出的任意 HTML 都不会撑破气泡。Markdown 表格会带统一的表头、行分割线与最小列宽，`.chat-table-scroll` 包裹层由 `MarkdownRenderNode` 输出，原始 HTML 表格则由表格自身兜底滚动。
- 滚动跟随状态由 `ChatViewShell` 的 JS 侧监听维护：只有「跟随 / 不跟随」翻转时才回调 .NET 触发重渲染，
  不要给消息区再加 `@onscroll` 处理器——每个 scroll 事件往返服务端会让整段对话按消息数重渲染一遍。
- 自行渲染消息正文时应把 `allowCacheWrites: !message.IsStreaming` 传给 `IMessageDisplayService.Render`；
  正文与思维链应分别传 `RenderPosition.Body` / `RenderPosition.Thinking`，渲染树可据此只对特定区域做处理
  （默认预设只对正文做 Markdown 渲染；思维链先经 `RawTextRenderNode` 按原始纯文本转义，再与正文一样经过
  `HtmlSanitizeNode` 清理并隔离内嵌 CSS）；
  是否复用渲染结果由渲染树里的 `RenderSequenceNode.CacheOutput` 决定，
  组件层不再维护第二套缓存。
  缓存区域内的节点必须是确定性渲染，读外部状态的节点应放在缓存区域之外。
- 折叠区域（`<details>`）的展开状态必须由界面自己持有：不要直接把 `open` 绑到 `IsGenerating()` 这类会在回合中途翻转的值。
  工具执行 / 后处理 / 等待回答期间单条消息已经结束生成，但回合仍在进行，折叠区域应保持展开；
  用户手动开合后以用户的选择为准（推荐 `open` 属性 + `@onclick:preventDefault` 自行切换，避免 `ontoggle` 与重渲染互相覆盖）。
  内置标准界面的「聚合工具调用」模式即按此规则处理「工具调用活动」块。
- 生成中的视觉反馈跟随 `Message.GenerationTarget`（`Thinking` / `Content` / `ToolCall`）：由宿主在流式增量到达时
  按最后发生变化的区域更新，退出首次生成时自动清空。内置界面据此在思维链标题旁与正文末尾输出 `.chat-stream-wave`
  波点（正文末尾额外带 `.chat-stream-tail`），不再给思维链或正文叠加扫光带；`.chat-stream-target` 扫光带只用于工具调用区域，
  也不再在正文中输出独立一行的光标或「生成中」文字；`ChatViewShell` 已提供对应基础样式。
- `Sender.System` 的消息由内置界面统一渲染为 `.chat-msg-system` 卡片（标签取 `msg.system`），与 AI / 用户气泡区分。
- 内置标准界面在 `ToolCallDisplayMode = Aggregated` 时，回合固定横向填满消息列，整块操作（重新生成 / 复制整块 / 删除整块）位于回合头部，
  分段内的操作条默认收起、悬停或聚焦时显示。

### 首页 Widget（IHomeWidget）

首页是可自定义的 Widget 工作台。实现 `IHomeWidget` 的组件会在插件加载时被自动发现，
可以由用户在首页的「添加 Widget」面板中加入、排序或移除；布局按 Widget 实例持久化，
因此同一个 Widget 可以出现多次（`AllowMultiple = true`）。

```razor
@attribute [HomeWidget(
    "my.plugin.widget",
    "widget.my.name",
    DescriptionKey = "widget.my.desc",
    Icon = "bi-stars",
    Order = 100)]
@implements IHomeWidget

<article>
    @Loc["widget.my.body"]
</article>

@code {
    [Parameter] public HomeWidgetContext Context { get; set; } = default!;
}
```

注意：

- 组件必须声明 `[Parameter] HomeWidgetContext Context`，且不要声明其它 `[Parameter]`——宿主只传这一个。
- `Id` 是布局持久化标识，已发布的 Widget 不要修改它。
- `IsDefault = true` 的 Widget 会在首次运行（尚无布局数据）时自动出现；用户保存过布局后不会再被强制加回。
- `NameKey` / `DescriptionKey` 与所有用户可见文本都必须本地化。
- 通过 `Context.SaveSettingsAsync` 保存实例配置；返回 `false` 时必须显式提示用户。
- 未知的 Widget Id 不会被静默丢弃：首页显示占位卡并记录错误，用户可移除。

完整设计、布局格式与错误处理约定见 [首页 Widget 系统](HomeWidgets.md)。

---

## 8. 本地化

### 文件结构

每个程序集可以为同一 culture 提供多份翻译文件：`Locales/` 目录下文件名以
`.{culture}.json` 结尾的都会被后缀匹配发现并按键合并。

```
Locales/
├── zh-CN.json          # 主文件（可选；小项目可以只有它）
├── nodes.zh-CN.json    # 按领域拆分的扩展文件
├── tools.zh-CN.json
├── en-US.json
├── nodes.en-US.json
└── tools.en-US.json
```

内置项目已经按领域拆分（`ShimmerChatBuiltin/Locales/` 的 `nodes.*`、`mcp.*`、
`imagegen.*` 等；`ShimmerChat/Locales/` 的 `theme.*`、`agent.*`、`debug.*` 等）。
新键放进对应领域的文件；没有明显归属时可以新建领域文件。主文件形态保持兼容
（`ShimmerChatLib/Locales/{culture}.json` 即未拆分的主文件）。

### 合并顺序与失败语义

- 先加载 en-US 基线，再用目标 culture 覆盖；目标缺失的键回退英文，仍缺失回退 Key 本身。
- 程序集之间按装配顺序（Lib → Builtin → 宿主 → 插件），后者覆盖前者。
- 同一程序集内按资源名排序依次合并，后合并者覆盖先合并者。
  重复键有契约测试守卫（`LocaleContractTests`），不要依赖覆盖行为。
- 单个文件解析失败只作废该文件：跳过并记录 `LogError`，不影响同 culture 的其它文件。
- 文件名不以 `.{culture}.json` 结尾、或不在 `Locales/` 目录下的资源不会被识别。

### Key 命名规范

| 前缀 | 用途 | 示例 |
|------|------|------|
| `tool.{name}` | 工具名称 | `"tool.my_tool"` |
| `tool.{name}.desc` | 工具描述 | `"tool.my_tool.desc"` |
| `node.{name}` | 节点标签 | `"node.my_fragment"` |
| `node.{name}.desc` | 节点描述 | `"node.my_fragment.desc"` |
| `prop.{node}.{prop}` | 属性标签 | `"prop.my_fragment.text"` |
| `prop.{node}.{prop}.hint` | 属性提示 | `"prop.my_fragment.text.hint"` |
| `panel.{name}` | 面板名称 | `"panel.my_panel"` |
| `panel.{name}.desc` | 面板描述 | `"panel.my_panel.desc"` |
| `category.{name}` | 分类名称 | `"category.utility"` |

### 示例

```json
// zh-CN.json
{
  "tool.my_tool": "我的工具",
  "tool.my_tool.desc": "执行自定义操作",
  "node.my_fragment": "我的片段",
  "prop.my_fragment.text": "文本内容",
  "prop.my_fragment.text.hint": "要注入的文本",
  "panel.my_panel": "我的面板",
  "panel.my_panel.desc": "自定义设置面板",
  "category.utility": "工具"
}
```

```json
// en-US.json
{
  "tool.my_tool": "My Tool",
  "tool.my_tool.desc": "Performs custom operations",
  "node.my_fragment": "My Fragment",
  "prop.my_fragment.text": "Text Content",
  "prop.my_fragment.text.hint": "Text to inject",
  "panel.my_panel": "My Panel",
  "panel.my_panel.desc": "Custom settings panel",
  "category.utility": "Utilities"
}
```

文件必须设为 `EmbeddedResource`（在 `.csproj` 中配置），启动时 `LocService` 自动从所有
已加载程序集发现并加载；发现规则的唯一定义是 `LocService.GetLocaleResourceNames`
（后缀 `.Locales.{文件名以 .{culture}.json 结尾}`），契约测试与文档都以它为准。

注意：`{领域}.{culture}.json` 形态的文件名会被 MSBuild 的文化推断分流到卫星程序集，
主程序集里反而找不到；必须显式标记 `WithCulture=false`：

```xml
<EmbeddedResource Include="Locales\*.json">
  <WithCulture>false</WithCulture>
  <CopyToOutputDirectory>Never</CopyToOutputDirectory>
  <CopyToPublishDirectory>Never</CopyToPublishDirectory>
</EmbeddedResource>
```

---

## 9. 调试技巧

1. 将插件 DLL 和依赖放入 `Plugins/{PluginName}/`，启动宿主
2. 检查控制台日志：`[ALC] Failed to load ...` 表示加载问题
3. 工具未出现 → 检查 `IAutoCreateToolV2` 实现是否完整，本地化 Key 是否存在
4. 节点未出现 → 检查 `[NodeInfo]` 是否正确标记，`CategoryKeys` 是否匹配 UI 筛选
5. 面板未出现 → 检查 `[PluginPanelAttribute]` 的 `PanelDisplayPlace` 是否匹配当前页面
6. 类型异常 → 确保插件只引用 `ShimmerChatLib`，共享依赖自动走默认 ALC
