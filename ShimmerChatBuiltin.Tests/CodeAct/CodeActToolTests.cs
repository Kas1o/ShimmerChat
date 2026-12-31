using SharperLLM.FunctionCalling;
using SharperLLM.Util;
using ShimmerChatBuiltin.CodeAct;
using ShimmerChatBuiltin.Tests.ImageGeneration;
using ShimmerChatLib;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.CodeAct;

/// <summary>
/// CodeAct 工具的核心契约：脚本执行、工具桥接、图像输出开关、取消与结构化失败。
/// </summary>
public class CodeActToolTests
{
    private const string OnePixelPngBase64Header =
        "iVBORw0KGgo="; // 只需 PNG 文件头；工具按文件头识别格式，不解析像素

    private static ToolInvocationContext Args(string code, string? imports = null)
    {
        var json = imports == null
            ? $$"""{"code":{{System.Text.Json.JsonSerializer.Serialize(code)}}}"""
            : $$"""{"code":{{System.Text.Json.JsonSerializer.Serialize(code)}},"using":{{System.Text.Json.JsonSerializer.Serialize(imports)}}}""";

        return new ToolInvocationContext
        {
            ToolCallId = "call_codeact",
            ToolName = CodeActToolV2.ToolName,
            ArgumentsJson = json,
            RoundIndex = 0
        };
    }

    private static PersistentEnv CreateEnv(IImageAttachmentService? images = null)
    {
        return new PersistentEnv
        {
            KVData = new Mock<IKVDataService>().Object,
            ToolRegistry = new Mock<IToolRegistry>().Object,
            Serializer = new Mock<IPreGenerationNodeSerializer>().Object,
            LocService = new Mock<ILocService>().Object,
            DebugOutput = new Mock<IDebugOutputService>().Object,
            ImageAttachments = images,
            Chat = new Chat { Name = "CodeActTest" },
            Agent = Agent.Create("CodeActTest", "")
        };
    }

    /// <summary>
    /// 本轮的瞬态环境：脚本通过 Fragments / SharedState / Api 读取的执行上下文。
    /// </summary>
    private static TransientEnv CreateTransient()
    {
        var transient = new TransientEnv();
        transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = "system prompt" },
            From = PromptBuilder.From.system
        });
        transient.SharedState["nickname"] = "Ada";
        transient.API = new APISetting
        {
            ChatClient = new Mock<SharperLLM.API.IChatCompletionClient>().Object,
            SupportsStreaming = true,
            SupportsToolCalling = true
        };
        return transient;
    }

    private static StubToolV3 Stub(string name,
        Func<ToolInvocationContext, CancellationToken, Task<ToolResult>> handler)
        => new(name, handler);

    [Fact]
    public async Task Execute_RunsScript_AndReturnsLastExpression()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(Args("var x = 40; x + 2"), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("42");
        result.Images.Should().BeNull();
    }

    [Fact]
    public async Task Execute_PrintOutput_IsAppendedAfterReturnValue()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(Args("""Print("hello"); 7"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("7");
        result.Content.Should().Contain("[stdout]");
        result.Content.Should().Contain("hello");
    }

    [Fact]
    public async Task Execute_CanCallAnotherTool_WithObjectArguments()
    {
        ToolInvocationContext? seen = null;
        var echo = Stub("echo", (context, _) =>
        {
            seen = context;
            return Task.FromResult(ToolResult.Ok("echo:ok"));
        });

        var tool = new CodeActToolV2([echo], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""await CallAsync("echo", new { message = "hi" })"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("echo:ok");

        seen.Should().NotBeNull();
        seen!.ToolName.Should().Be("echo");
        seen.ArgumentsJson.Should().Contain("\"message\"");
        seen.ArgumentsJson.Should().Contain("\"hi\"");
        seen.RoundIndex.Should().Be(0);
    }

    [Fact]
    public async Task Execute_CallAsync_TurnsToolFailureIntoStructuredCodeActFailure()
    {
        var broken = Stub("broken", (_, _) =>
            Task.FromResult(ToolResult.Fail(ToolErrorCodes.InvalidArguments, "missing 'query'")));

        var tool = new CodeActToolV2([broken], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""await CallAsync("broken")"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
        result.ErrorMessage.Should().Contain("missing 'query'");
    }

    [Fact]
    public async Task Execute_CallToolAsync_ExposesFailureWithoutThrowing()
    {
        var broken = Stub("broken", (_, _) =>
            Task.FromResult(ToolResult.Fail(ToolErrorCodes.ServiceError, "provider down")));

        var tool = new CodeActToolV2([broken], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                var r = await CallToolAsync("broken");
                r.Status + "|" + r.ErrorCode
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("Failed|TOOL_SERVICE_ERROR");
    }

    [Fact]
    public async Task Execute_DoesNotForwardToolImagesAutomatically()
    {
        var imageTool = Stub("read_image", (_, _) => Task.FromResult(
            ToolResult.Ok("image attached", [MessageImage.FromFile("a.png", "image/png")])));

        var tool = new CodeActToolV2([imageTool], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""await CallAsync("read_image")"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Images.Should().BeNull();
    }

    [Fact]
    public async Task Execute_ImagesAddResult_PutsToolImagesIntoTheContainer()
    {
        var imageTool = Stub("read_image", (_, _) => Task.FromResult(
            ToolResult.Ok("image attached", [MessageImage.FromFile("a.png", "image/png")])));
        var attachments = new FakeImageAttachmentService();

        var tool = new CodeActToolV2([imageTool], CreateEnv(attachments), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                var r = await CallToolAsync("read_image");
                Images.Add(r);
                r.Content
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("image attached");
        result.Images.Should().ContainSingle();
        result.Images![0].FileName.Should().Be("a.png");

        // Images.Add 登记的是工具已落盘产物的文件引用：不能产生第二份存储
        attachments.Saved.Should().BeEmpty("搬运文件引用不落盘");
        attachments.SavedProcessings.Should().BeEmpty();
    }

    [Fact]
    public async Task Execute_ImagesAddSingleImage_BuildsInlineDataUrl()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args($$"""
                Images.Add(MessageImage.FromBase64("{{OnePixelPngBase64Header}}", "image/png"));
                Images.Count + "|" + Images.Urls[0]
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("1|data:image/png;base64,");
        result.Images.Should().ContainSingle();
    }

    [Fact]
    public async Task Execute_ImagesContainer_CanFilterWhichToolImagesAreReturned()
    {
        var readTool = Stub("read_image", (_, _) => Task.FromResult(
            ToolResult.Ok("read", [MessageImage.FromFile("a.png", "image/png")])));
        var drawTool = Stub("generate_image", (_, _) => Task.FromResult(
            ToolResult.Ok("generated", [MessageImage.FromFile("b.png", "image/png")])));

        var tool = new CodeActToolV2([readTool, drawTool], CreateEnv(new FakeImageAttachmentService()), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                var a = await CallToolAsync("read_image");
                var b = await CallToolAsync("generate_image");
                Images.Add(b);
                a.Content + "|" + b.Content
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("read|generated");
        result.Images.Should().ContainSingle();
        result.Images![0].FileName.Should().Be("b.png");
    }

    [Fact]
    public async Task Execute_ImageOutputDisabled_BlocksAddingImages()
    {
        var imageTool = Stub("read_image", (_, _) => Task.FromResult(
            ToolResult.Ok("image attached", [MessageImage.FromFile("a.png", "image/png")])));

        var tool = new CodeActToolV2([imageTool], CreateEnv(), new TransientEnv(), imageOutputEnabled: false);

        var toolImagesStillVisible = await tool.ExecuteAsync(
            Args("""
                var r = await CallToolAsync("read_image");
                r.Images.Count
                """),
            CancellationToken.None);

        // 工具结果本身仍可被脚本检查，只是不能放进返回容器。
        toolImagesStillVisible.Status.Should().Be(ToolResultStatus.Completed);
        toolImagesStillVisible.Content.Should().Be("1");
        toolImagesStillVisible.Images.Should().BeNull();

        var addResult = await tool.ExecuteAsync(
            Args("""
                var r = await CallToolAsync("read_image");
                Images.Add(r)
                """),
            CancellationToken.None);

        addResult.Status.Should().Be(ToolResultStatus.Failed);
        addResult.ErrorCode.Should().Be(ToolErrorCodes.ImageOutputDisabled);

        var addImage = await tool.ExecuteAsync(
            Args($$"""await AddImageAsync(Convert.FromBase64String("{{OnePixelPngBase64Header}}"), "image/png")"""),
            CancellationToken.None);

        addImage.Status.Should().Be(ToolResultStatus.Failed);
        addImage.ErrorCode.Should().Be(ToolErrorCodes.ImageOutputDisabled);
    }

    [Fact]
    public async Task Execute_ImagesContainer_RejectsMoreThanTheLimit()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args($$"""
                var image = MessageImage.FromBase64("{{OnePixelPngBase64Header}}", "image/png");
                for (var i = 0; i <= CodeActGlobals.MaxImages; i++)
                    Images.Add(image);
                0
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.OutputWriteFailed);
        result.ErrorMessage.Should().Contain("Image limit reached");
    }

    [Fact]
    public async Task Execute_ImagesAddStoredImageWithoutStorage_FailsExplicitly()
    {
        var tool = new CodeActToolV2([], CreateEnv(images: null), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""Images.Add(MessageImage.FromFile("missing.png", "image/png"))"""),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.ConfigInvalid);
        result.ErrorMessage.Should().Contain("image storage is unavailable");
    }

    [Fact]
    public async Task Execute_AddImage_SavesImageAndReturnsDisplayUrl()
    {
        var images = new FakeImageAttachmentService();
        var tool = new CodeActToolV2([], CreateEnv(images), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args($$"""
                var url = await AddImageAsync(Convert.FromBase64String("{{OnePixelPngBase64Header}}"), "image/png");
                url
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("/userimages/");
        result.Images.Should().ContainSingle();
        images.Saved.Should().ContainSingle();
        images.Saved[0].ContentType.Should().Be("image/png");
    }

    [Fact]
    public async Task Execute_AddImage_FollowsTheGlobalUploadProcessing()
    {
        // 脚本读入的任意图像与 read_image 的 auto 语义一致：跟随全局上传处理设置，
        // 否则 CodeAct 成为唯一绕过应用体积控制的图像入口
        var images = new FakeImageAttachmentService
        {
            UploadProcessing = new ImageProcessingOptions { PixelBudget = 1024L * 1024 }
        };
        var tool = new CodeActToolV2([], CreateEnv(images), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args($$"""await AddImageAsync(Convert.FromBase64String("{{OnePixelPngBase64Header}}"), "image/png")"""),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        images.SavedProcessings.Should().ContainSingle()
            .Which.PixelBudget.Should().Be(1024L * 1024);
    }

    [Fact]
    public async Task Execute_AddImage_GlobalOriginalMode_SavesWithoutProcessing()
    {
        // 全局为原图模式（默认）时跟随为 null：行为与旧版完全一致
        var images = new FakeImageAttachmentService();
        var tool = new CodeActToolV2([], CreateEnv(images), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args($$"""await AddImageAsync(Convert.FromBase64String("{{OnePixelPngBase64Header}}"), "image/png")"""),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        images.SavedProcessings.Should().ContainSingle().Which.Should().BeNull();
    }

    [Fact]
    public async Task Execute_AddImageWithoutStorage_FailsExplicitly()
    {
        var tool = new CodeActToolV2([], CreateEnv(images: null), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args($$"""await AddImageAsync(Convert.FromBase64String("{{OnePixelPngBase64Header}}"), "image/png")"""),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.ConfigInvalid);
    }

    [Fact]
    public async Task Execute_CompilationError_IsReportedWithDiagnostics()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(Args("var x = ;"), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.CodeCompilationError);
        result.ErrorMessage.Should().Contain("failed to compile");
        result.Details.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Execute_RuntimeException_IsReportedAsCodeExecutionError()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""throw new InvalidOperationException("boom");"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.CodeExecutionError);
        result.ErrorMessage.Should().Contain("boom");
    }

    [Fact]
    public async Task Execute_UserCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tool.ExecuteAsync(Args("1 + 1"), cts.Token));
    }

    [Fact]
    public async Task Execute_UnawaitedTaskReturnValue_IsUnwrapped()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(Args("Task.FromResult(5)"), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("5");
    }

    [Fact]
    public async Task Execute_UsingParameter_AddsExtraImports()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""Regex.IsMatch("abc", "^a")""", "System.Text.RegularExpressions"),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("true");
    }

    [Fact]
    public async Task Execute_TopLevelUsingVar_IsSupportedAndDisposesResource()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                class DisposableProbe : IDisposable
                {
                    public bool Disposed { get; private set; }
                    public void Dispose() { Disposed = true; }
                }

                using var probe = new DisposableProbe();
                probe
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("\"Disposed\": true");
    }

    [Fact]
    public async Task Execute_TopLevelAwaitUsingVar_IsSupportedWithTopLevelAwait()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                class AsyncDisposableProbe : IAsyncDisposable
                {
                    public bool Disposed { get; private set; }
                    public ValueTask DisposeAsync()
                    {
                        Disposed = true;
                        return ValueTask.CompletedTask;
                    }
                }

                await using var probe = new AsyncDisposableProbe();
                await Task.Yield();
                probe
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("\"Disposed\": true");
    }

    [Fact]
    public async Task Execute_TopLevelUsingVar_KeepsTopLevelVariablesAndLocalFunctionWorking()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                using System.IO;
                var before = 40;
                using var stream = new MemoryStream();
                var after = 2;
                string Describe(Stream s) => s.CanRead ? "readable" : "not readable";
                await Task.Yield();
                $"{before + after}|{Describe(stream)}"
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("42|readable");
    }

    [Fact]
    public async Task Execute_TopLevelUsingVar_AllowsVoidFinalExpression()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                using var stream = new MemoryStream();
                Print("printed from script")
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("[stdout]");
        result.Content.Should().Contain("printed from script");
    }

    [Fact]
    public async Task Execute_TopLevelUsingVar_StillReportsCompilationErrors()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""
                using var stream = new MemoryStream();
                MissingSymbol
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.CodeCompilationError);
        result.ErrorMessage.Should().Contain("failed to compile");
        result.Details.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Execute_UnknownTool_ListsAvailableTools()
    {
        var echo = Stub("echo", (_, _) => Task.FromResult(ToolResult.Ok("ok")));
        var tool = new CodeActToolV2([echo], CreateEnv(), new TransientEnv());

        var result = await tool.ExecuteAsync(
            Args("""await CallAsync("missing")"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.InvalidArguments);
        result.ErrorMessage.Should().Contain("echo");
    }

    [Fact]
    public void GetDefinition_AdvertisesScriptApiAndAvailableTools()
    {
        var echo = Stub("echo", (_, _) => Task.FromResult(ToolResult.Ok("ok")));
        var tool = new CodeActToolV2([echo], CreateEnv(), new TransientEnv());

        var definition = tool.GetDefinition();

        definition.name.Should().Be("codeact_csharp");
        definition.description.Should().Contain("CallAsync");
        definition.description.Should().Contain("AddImageAsync");
        definition.description.Should().Contain("Fragments");
        definition.description.Should().Contain("SharedState");
        definition.description.Should().Contain("echo");
        definition.parameters.Should().NotBeNull();
        definition.parameters!.Select(p => p.parameter.name)
            .Should().BeEquivalentTo(["code", "using"]);
    }

    [Fact]
    public async Task Execute_ToolsProperty_SeesToolsAddedAfterInstanceCreation()
    {
        var env = CreateEnv();
        var tools = new List<IToolV2>();
        var tool = new CodeActToolV2(tools, env, new TransientEnv());

        tools.Add(Stub("later_tool", (_, _) => Task.FromResult(ToolResult.Ok("late"))));

        var result = await tool.ExecuteAsync(Args("Tools"), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("later_tool");
    }

    [Fact]
    public async Task Execute_ExposesRoundExecutionContext()
    {
        var tool = new CodeActToolV2([], CreateEnv(), CreateTransient());

        var result = await tool.ExecuteAsync(
            Args("""
                Fragments.Count + "|" + Fragments[0].Message.Content + "|" + Fragments[0].From + "|"
                    + SharedState["nickname"] + "|" + Api?.SupportsToolCalling
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("1|system prompt|system|Ada|True");
    }

    [Fact]
    public async Task Execute_ExecutionContextIsReadAtExecutionTime()
    {
        var transient = CreateTransient();
        var tool = new CodeActToolV2([], CreateEnv(), transient);

        // 前生成管线在工具创建之后仍会继续改上下文（后续节点加片段、替换 SharedState、
        // 选 API）。脚本必须看到最终状态，而不是创建工具那一刻的快照。
        transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = "late fragment" },
            From = PromptBuilder.From.user
        });
        transient.SharedState = new Dictionary<string, object> { ["nickname"] = "Grace" };
        transient.API = null;

        var result = await tool.ExecuteAsync(
            Args("""
                Fragments.Count + "|" + Fragments[1].Message.Content + "|" + SharedState["nickname"]
                    + "|" + (Api == null)
                """),
            CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Be("2|late fragment|Grace|True");
    }

    [Fact]
    public async Task Execute_SharedStateIsReadOnly()
    {
        var tool = new CodeActToolV2([], CreateEnv(), CreateTransient());

        var result = await tool.ExecuteAsync(
            Args("""SharedState["nickname"] = "changed"; 1"""), CancellationToken.None);

        // 上下文只读：写管线状态应在编译期被拒绝，而不是运行期偷偷改掉本轮状态。
        result.Status.Should().Be(ToolResultStatus.Failed);
        result.ErrorCode.Should().Be(ToolErrorCodes.CodeCompilationError);
    }

    [Fact]
    public async Task Execute_ScriptOutputWithUnpairedSurrogate_IsNormalizedBeforeReturning()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());

        // 脚本可以像真实故障中的 Substring 截断那样留下半个代理对；工具返回给宿主的
        // 文本必须是合法 UTF-16，否则 BSON 持久化会失败。
        var result = await tool.ExecuteAsync(
            Args("""Print("A" + (char)0xD83D + "B");"""), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().Contain("A\uFFFDB");
        HasUnpairedSurrogate(result.Content!).Should().BeFalse();
    }

    [Fact]
    public async Task Execute_TruncationAtMaxResultChars_DoesNotSplitSurrogatePair()
    {
        var tool = new CodeActToolV2([], CreateEnv(), new TransientEnv());
        var script = $"new string('a', {CodeActToolV2.MaxResultChars - 1}) + (char)0xD83D + (char)0xDE00 + \"tail\"";

        var result = await tool.ExecuteAsync(Args(script), CancellationToken.None);

        result.Status.Should().Be(ToolResultStatus.Completed);
        result.Content.Should().StartWith(new string('a', CodeActToolV2.MaxResultChars - 1));
        result.Content.Should().Contain("[output truncated:");
        HasUnpairedSurrogate(result.Content!).Should().BeFalse();
    }

    private static bool HasUnpairedSurrogate(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class StubToolV3 : IToolV3
    {
        private readonly Func<ToolInvocationContext, CancellationToken, Task<ToolResult>> _handler;

        public StubToolV3(string name,
            Func<ToolInvocationContext, CancellationToken, Task<ToolResult>> handler)
        {
            Name = name;
            _handler = handler;
        }

        public string Name { get; }

        public Tool GetDefinition() => new()
        {
            name = Name,
            description = $"stub tool {Name}",
            parameters = []
        };

        public Task<ToolResult> ExecuteAsync(ToolInvocationContext context, CancellationToken ct)
            => _handler(context, ct);
    }
}
