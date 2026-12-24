using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.Variable;

[NodeInfo("node.variableinject", Icon = "💉", Color = "var(--node-prompt)", CategoryKeys = ["category.content", "category.fragment"], DescriptionKey = "node.variableinject.desc")]
public class VariableInjectNode : IPreGenerationNode
{
    internal const string DefaultScribanTemplate = "<inject_variables>{{ formatted_variables }}</inject_variables>";

    /// <summary>旧的 string.Format 模板，仅在 UseScriban 关闭时使用。</summary>
    [NodeProperty("prop.variableinject.template", HintKey = "prop.variableinject.template.hint", MultiLine = true)]
    public string template {get;set;} = "<inject_variables>{0}</inject_variables>";

    /// <summary>是否用 Scriban 模板生成注入内容；关闭时保留旧的 string.Format 行为。</summary>
    [NodeProperty("prop.variableinject.use_scriban", HintKey = "prop.variableinject.use_scriban.hint")]
    public bool UseScriban { get; set; }

    /// <summary>
    /// Scriban 模板。可用变量：variables（name / value / text / type / scope）、formatted_variables、variable_count。
    /// </summary>
    [NodeProperty("prop.variableinject.template_scriban", HintKey = "prop.variableinject.template_scriban.hint", MultiLine = true)]
    public string Template { get; set; } = DefaultScribanTemplate;

    // TODO: 添加属性、分别管理添加对话变量 or 添加Agent变量。
    
    public async Task<NodeResult> ExecuteAsync(PreNodeExecutionContext context)
    {
        // 获取变量
        var persistentEnv = context.Env.Persistent;
        var loc = persistentEnv.LocService;
        var variables = VariableManager.GetAggregatedVariables(persistentEnv.KVData,persistentEnv.ChatGuid, persistentEnv.AgentGuid);
        


        var nodeModel = BuildTemplateModel(variables, out var formattedVariables);

        string content;
        if (UseScriban)
        {
            var model = ScribanExecutionContext.CreatePreModel(context, nodeModel);
            var rendered = ScribanPromptRenderer.Render(Template, model);
            if (!rendered.Success)
            {
                return NodeResult.Failure(
                    NodeErrorCodes.TemplateRenderError,
                    loc.Format("node_err.template_render_failed", rendered.ErrorText),
                    rendered.Details);
            }

            content = rendered.Text ?? string.Empty;
        }
        else
        {
            content = string.Format(template, formattedVariables);
        }

        // 添加消息
        context.Env.Transient.Fragments.Add(new ContextSegment {
            Message = content,
            From = SharperLLM.Util.PromptBuilder.From.system,
            SourceType = typeof(VariableInjectNode)
        });

        return NodeResult.SuccessResult();
    }

    internal static Scriban.Runtime.ScriptObject BuildTemplateModel(VariableSet variables, out string formattedVariables)
    {
        var entries = new List<(Variable Variable, string Text)>(variables.Variables.Count);
        foreach (var variable in variables.Variables)
            entries.Add((variable, variable.GetValue().ToString() ?? string.Empty));

        formattedVariables = string.Join("\n", entries.Select(entry => $"{entry.Variable.Name}: {entry.Text}"));
        var items = ScribanPromptRenderer.CreateArray(entries.Select(entry =>
            (object?)ScribanPromptRenderer.CreateObject(
                ("name", entry.Variable.Name),
                ("value", entry.Variable.GetValue()),
                ("text", entry.Text),
                ("type", entry.Variable.Type.ToString().ToLowerInvariant()),
                ("scope", entry.Variable.Scope.ToString().ToLowerInvariant()))));
        return ScribanPromptRenderer.CreateModel(
            ("variables", items),
            ("formatted_variables", formattedVariables),
            ("variable_count", variables.Variables.Count));
    }
}
