using System.Text;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using SharperLLM.Util;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Decision;

/// <summary>
/// 决策类节点共享的输入来源解析器。完整对话 / 用户输入只读取本轮已构建的
/// <see cref="TransientEnv.Fragments"/>，不会回头读取原始 Chat 消息树，避免与当前上下文裁剪、
/// 注入或分支选择不同步。
/// </summary>
public sealed class DecisionInputResolver : IDecisionInputResolver
{
    private static readonly ScriptOptions BaseScriptOptions = ScriptOptions.Default
        .WithImports(
            "System",
            "System.Linq",
            "System.Text",
            "System.Collections.Generic",
            "SharperLLM.Util",
            "ShimmerChatLib",
            "ShimmerChatLib.Generation",
            "ShimmerChatLib.Interface")
        .WithReferences(
            typeof(Enumerable).Assembly,
            typeof(PromptBuilder).Assembly,
            typeof(PreGenerationEnv).Assembly,
            typeof(StringBuilder).Assembly,
            typeof(System.Text.RegularExpressions.Regex).Assembly,
            typeof(Newtonsoft.Json.JsonConvert).Assembly);

    public async Task<DecisionInputResolution> ResolveAsync(
        DecisionInputSource source,
        PreNodeExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);

        var loc = context.Env.Persistent.LocService;
        var fragments = context.Env.Transient.Fragments;

        switch (source.Mode)
        {
            case DecisionInputSourceMode.FullConversation:
            {
                if (fragments.Count == 0)
                    return DecisionInputResolution.Failure(
                        NodeErrorCodes.DecisionInputNoMessages,
                        loc["node_err.decision_input_no_messages"]);

                if (source.UseScriban)
                {
                    var rendered = RenderFullConversation(fragments, source.Template, context);
                    if (!rendered.Success)
                    {
                        return DecisionInputResolution.Failure(
                            NodeErrorCodes.TemplateRenderError,
                            loc.Format("node_err.template_render_failed", rendered.ErrorText),
                            rendered.Details);
                    }

                    return DecisionInputResolution.Ok(rendered.Text ?? string.Empty);
                }

                return DecisionInputResolution.Ok(FormatConversation(fragments));
            }

            case DecisionInputSourceMode.UserInput:
            {
                if (fragments.Count == 0)
                    return DecisionInputResolution.Failure(
                        NodeErrorCodes.DecisionInputNoMessages,
                        loc["node_err.decision_input_no_messages"]);

                ContextSegment? selected;
                if (source.UserInputLastMessageOnly)
                {
                    var last = fragments[^1];
                    if (last.From != PromptBuilder.From.user)
                    {
                        return DecisionInputResolution.Failure(
                            NodeErrorCodes.DecisionInputLastMessageNotUser,
                            loc.Format("node_err.decision_input_last_not_user", RoleName(last.From)));
                    }

                    selected = last;
                }
                else
                {
                    selected = fragments.LastOrDefault(f => f.From == PromptBuilder.From.user);
                    if (selected is null)
                    {
                        return DecisionInputResolution.Failure(
                            NodeErrorCodes.DecisionInputNoUserMessage,
                            loc["node_err.decision_input_no_user_message"]);
                    }
                }

                var content = selected.Message.Content ?? "";
                if (string.IsNullOrWhiteSpace(content))
                {
                    return DecisionInputResolution.Failure(
                        NodeErrorCodes.DecisionInputEmpty,
                        loc["node_err.decision_input_empty"]);
                }

                return DecisionInputResolution.Ok(content);
            }

            case DecisionInputSourceMode.CustomCode:
                return await EvaluateCodeAsync(source, context, cancellationToken).ConfigureAwait(false);

            default:
                return DecisionInputResolution.Failure(
                    NodeErrorCodes.ParameterError,
                    $"Unknown decision input source mode '{source.Mode}'.");
        }
    }

    private static async Task<DecisionInputResolution> EvaluateCodeAsync(
        DecisionInputSource source,
        PreNodeExecutionContext context,
        CancellationToken cancellationToken)
    {
        var loc = context.Env.Persistent.LocService;
        if (string.IsNullOrWhiteSpace(source.CustomCode))
            return DecisionInputResolution.Failure(
                NodeErrorCodes.DecisionInputCodeError,
                loc["node_err.decision_input_code_empty"]);

        var options = BaseScriptOptions;
        if (!string.IsNullOrWhiteSpace(source.CustomUsings))
        {
            var extraImports = source.CustomUsings
                .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (extraImports.Count > 0)
                options = options.AddImports(extraImports);
        }

        var globals = new DecisionInputScriptGlobals(context.Env, cancellationToken);
        string? result;
        try
        {
            result = await CSharpScript.EvaluateAsync<string>(
                source.CustomCode,
                options,
                globals,
                typeof(DecisionInputScriptGlobals),
                cancellationToken).ConfigureAwait(false);
        }
        catch (CompilationErrorException ex)
        {
            return DecisionInputResolution.Failure(
                NodeErrorCodes.DecisionInputCodeError,
                loc.Format("node_err.decision_input_code_compile_failed", string.Join("; ", ex.Diagnostics)),
                ex.ToString());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return DecisionInputResolution.Failure(
                NodeErrorCodes.DecisionInputCodeError,
                loc.Format("node_err.decision_input_code_runtime_failed", ex.Message),
                ex.ToString());
        }

        if (string.IsNullOrWhiteSpace(result))
        {
            return DecisionInputResolution.Failure(
                NodeErrorCodes.DecisionInputEmpty,
                loc["node_err.decision_input_code_empty_result"]);
        }

        return DecisionInputResolution.Ok(result);
    }

    /// <summary>把本轮上下文片段转为带角色标签的文本；每个片段用空行分隔。</summary>
    public static string FormatConversation(IReadOnlyList<ContextSegment> fragments)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < fragments.Count; i++)
        {
            var fragment = fragments[i];
            if (i > 0)
                builder.Append("\n\n");
            builder.Append('[').Append(RoleName(fragment.From)).Append("]\n");
            builder.Append(fragment.Message.Content ?? "");
        }

        return builder.ToString();
    }

    /// <summary>用 Scriban 渲染 FullConversation 输入；fragments 暴露 role / content 供自定义排版。</summary>
    internal static ScribanRenderResult RenderFullConversation(
        IReadOnlyList<ContextSegment> fragments,
        string template,
        PreNodeExecutionContext executionContext)
    {
        var conversation = FormatConversation(fragments);
        var items = ScribanPromptRenderer.CreateArray(fragments.Select((fragment, index) =>
            (object?)ScribanPromptRenderer.CreateObject(
                ("index", index),
                ("role", RoleName(fragment.From)),
                ("content", fragment.Message.Content ?? string.Empty))));
        var nodeModel = ScribanPromptRenderer.CreateModel(
            ("conversation", conversation),
            ("fragments", items),
            ("count", items.Count));
        var model = ScribanExecutionContext.CreatePreModel(executionContext, nodeModel);
        return ScribanPromptRenderer.Render(template, model);
    }

    private static string RoleName(PromptBuilder.From from) => from switch
    {
        PromptBuilder.From.user => "user",
        PromptBuilder.From.assistant => "assistant",
        PromptBuilder.From.system => "system",
        PromptBuilder.From.tool_result => "tool_result",
        _ => from.ToString()
    };
}

/// <summary>
/// 自定义输入代码的 globals。脚本最终必须返回 string。
/// 这是进程内全权限 C#，与 AdvancedIfNode / CodeAct 一样没有沙箱，只应配置可信代码。
/// </summary>
public sealed class DecisionInputScriptGlobals
{
    private readonly PreGenerationEnv _env;

    public DecisionInputScriptGlobals(PreGenerationEnv env, CancellationToken ct)
    {
        _env = env;
        Ct = ct;
    }

    public CancellationToken Ct { get; }

    public IReadOnlyList<ContextSegment> Fragments => _env.Transient.Fragments;

    public Dictionary<string, object> SharedState => _env.Transient.SharedState;

    public PersistentEnv Persistent => _env.Persistent;

    public IKVDataService KVData => _env.Persistent.KVData;

    public Chat Chat => _env.Persistent.Chat;

    public Agent Agent => _env.Persistent.Agent;

    public string? LastMessage => Fragments.Count == 0 ? null : Fragments[^1].Message.Content;

    public string? LastUserMessage =>
        Fragments.LastOrDefault(f => f.From == PromptBuilder.From.user)?.Message.Content;

    public string ConversationText => DecisionInputResolver.FormatConversation(Fragments);
}
