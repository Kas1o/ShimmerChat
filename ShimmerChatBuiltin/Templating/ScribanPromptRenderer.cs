using System.Collections;
using Scriban;
using Scriban.Runtime;
using Scriban.Syntax;

namespace ShimmerChatBuiltin.Templating
{
    /// <summary>一次模板渲染的结果；失败时保留 Scriban 给出的原始诊断。</summary>
    internal sealed record ScribanRenderResult(bool Success, string? Text, string? Error, string? Details)
    {
        public string ErrorText => Error ?? "Unknown template error";

        public static ScribanRenderResult Ok(string text) => new(true, text, null, null);

        public static ScribanRenderResult Failure(string error, string? details = null)
            => new(false, null, error, details ?? error);
    }

    /// <summary>
    /// 项目内所有可编辑 Prompt 共用的 Scriban 渲染入口。
    /// <para>
    /// 模板作者是可信配置者：这里不限制成员赋值，也不拦截宿主开放的函数或 IO。
    /// 严格模式只负责把未知变量、语法错误和输出超限变成显式失败，避免静默渲染出残缺 Prompt。
    /// </para>
    /// </summary>
    internal static class ScribanPromptRenderer
    {
        /// <summary>单次渲染的输出上限，防止模板循环失控耗尽宿主内存。</summary>
        internal const int MaxOutputChars = 10_000_000;

        /// <summary>非字符串值转成字符串时的上限。</summary>
        internal const int MaxStringConversionChars = 1_000_000;

        public static ScribanRenderResult Render(string templateSource, ScriptObject model)
        {
            try
            {
                var template = Template.Parse(templateSource ?? string.Empty);
                if (template.HasErrors)
                {
                    var messages = template.Messages
                        .Select(message => message.ToString())
                        .ToArray();
                    return ScribanRenderResult.Failure(
                        string.Join(Environment.NewLine, messages),
                        string.Join(Environment.NewLine, messages));
                }

                var context = new TemplateContext
                {
                    StrictVariables = true,
                    EnableRelaxedMemberAccess = false,
                    EnableRelaxedTargetAccess = false,
                    EnableRelaxedIndexerAccess = false,
                    EnableRelaxedFunctionAccess = false,
                    OnOutputLimit = ScriptLimitBehavior.Throw,
                    OnStringLimit = ScriptLimitBehavior.Throw,
                    OutputLimit = MaxOutputChars,
                    LimitToString = MaxStringConversionChars
                };
                context.PushGlobal(model);
                return ScribanRenderResult.Ok(template.Render(context));
            }
            catch (ScriptRuntimeException ex)
            {
                return ScribanRenderResult.Failure(ex.Message, ex.ToString());
            }
            catch (Exception ex)
            {
                // 渲染器内部异常同样属于模板失败，由节点转换成带错误码的显式结果，不能静默回退到旧文本。
                return ScribanRenderResult.Failure(ex.Message, ex.ToString());
            }
        }

        public static ScriptObject CreateModel(params (string Name, object? Value)[] entries)
        {
            var model = new ScriptObject();
            foreach (var (name, value) in entries)
                model[name] = ToScriptValue(value);
            return model;
        }

        public static ScriptObject CreateObject(params (string Name, object? Value)[] properties)
            => CreateModel(properties);

        public static ScriptArray CreateArray(IEnumerable<object?> items)
        {
            var array = new ScriptArray();
            foreach (var item in items)
                array.Add(ToScriptValue(item));
            return array;
        }

        public static object? ToScriptValue(object? value)
        {
            if (value is null or ScriptObject or ScriptArray)
                return value;

            if (value is string or char or bool or byte or sbyte or short or ushort
                or int or uint or long or ulong or float or double or decimal
                or DateTime or DateTimeOffset or Guid or Enum)
                return value;

            if (value is IDictionary<string, object?> dictionary)
            {
                var obj = new ScriptObject();
                foreach (var (key, item) in dictionary)
                    obj[key] = ToScriptValue(item);
                return obj;
            }

            if (value is IDictionary nonGeneric)
            {
                var obj = new ScriptObject();
                foreach (DictionaryEntry entry in nonGeneric)
                {
                    if (entry.Key is string key)
                        obj[key] = ToScriptValue(entry.Value);
                }
                return obj;
            }

            if (value is IEnumerable sequence)
            {
                var array = new ScriptArray();
                foreach (var item in sequence)
                    array.Add(ToScriptValue(item));
                return array;
            }

            return value;
        }
    }
}
