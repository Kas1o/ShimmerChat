using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    /// <summary>
    /// 把消息内嵌的 CSS 限定到单独的作用域。
    ///
    /// 样式表会被角度解析后重写：普通规则的选择器统一加上作用域前缀，@keyframes 改名为
    /// 带作用域的私有名称并同步改写 animation / animation-name 引用；@import、@font-face、
    /// @property 等会影响全局环境或加载外部资源的规则直接丢弃。HTML 片段经过 HtmlSanitizer
    /// 之后才会进入这里，因此声明本身已经过属性白名单与危险值过滤。
    /// </summary>
    internal static class CssScopeRewriter
    {
        private static readonly Regex RootSelectorPattern = new(
            @"^(?::root|html|body)(?=$|[\s>+~.#\[:])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex ExistingScopePrefixPattern = new(
            @"^\s*\[\s*data-html-scope\s*=\s*(?:""[^""]*""|'[^']*')\s*\]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static CssParser CreateParser() => new(new CssParserOptions
        {
            IsIncludingUnknownRules = true,
            IsIncludingUnknownDeclarations = true,
            IsNotResolvingRelativeUrls = true,
            IsToleratingInvalidSelectors = true
        });

        public static void CollectKeyframeNames(ICssStyleSheet sheet, List<string> names)
        {
            if (sheet?.Rules is null) return;
            CollectKeyframeNames(sheet.Rules, names);
        }

        private static void CollectKeyframeNames(ICssRuleList rules, List<string> names)
        {
            foreach (var rule in rules)
            {
                switch (rule)
                {
                    case ICssKeyframesRule keyframes when !string.IsNullOrEmpty(keyframes.Name):
                        if (!names.Contains(keyframes.Name, StringComparer.Ordinal))
                            names.Add(keyframes.Name);
                        break;
                    case ICssGroupingRule grouping:
                        CollectKeyframeNames(grouping.Rules, names);
                        break;
                }
            }
        }

        public static Dictionary<string, string> BuildKeyframeMap(IEnumerable<string> names, string scopeId)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var name in names)
            {
                if (!map.ContainsKey(name))
                    map[name] = $"hs-{scopeId}-k{index++}";
            }

            return map;
        }

        public static string ScopeStyleSheet(ICssStyleSheet sheet, string scopeId,
            IReadOnlyDictionary<string, string> keyframeMap)
        {
            var builder = new StringBuilder();
            AppendRules(builder, sheet.Rules, scopeId, keyframeMap, 0);
            return builder.ToString();
        }

        private static void AppendRules(StringBuilder builder, ICssRuleList rules, string scopeId,
            IReadOnlyDictionary<string, string> keyframeMap, int depth)
        {
            foreach (var rule in rules)
            {
                switch (rule)
                {
                    case ICssStyleRule styleRule:
                        AppendStyleRule(builder, styleRule, scopeId, keyframeMap, depth);
                        break;

                    case ICssKeyframesRule keyframes:
                        AppendKeyframes(builder, keyframes, keyframeMap, depth);
                        break;

                    case ICssLayerRule layer:
                        // 有名字的 layer 会进入全页共享的层叠顺序，必须套上作用域；
                        // 语句形式（@layer a, b;）只调整全局顺序，直接丢弃。
                        if (layer.IsStatement) break;
                        AppendIndent(builder, depth);
                        builder.Append("@layer");
                        if (!string.IsNullOrWhiteSpace(layer.Name))
                            builder.Append(' ').Append(PrefixLayerName(layer.Name, scopeId));
                        builder.Append(" {\n");
                        AppendRules(builder, layer.Rules, scopeId, keyframeMap, depth + 1);
                        AppendIndent(builder, depth);
                        builder.Append("}\n");
                        break;

                    case ICssMediaRule media:
                        AppendGroupingRule(builder, media, "@media", media.Media?.MediaText,
                            scopeId, keyframeMap, depth);
                        break;

                    case ICssSupportsRule supports:
                        AppendGroupingRule(builder, supports, "@supports",
                            GetPrelude(ExtractAtKeyword(supports.CssText), supports.CssText),
                            scopeId, keyframeMap, depth);
                        break;

                    case ICssContainerRule container:
                        AppendGroupingRule(builder, container, "@container",
                            GetPrelude(ExtractAtKeyword(container.CssText), container.CssText),
                            scopeId, keyframeMap, depth);
                        break;

                    // @import / @font-face / @page / @namespace / @property 等规则
                    // 会影响全局环境或加载外部资源，不进入输出。
                    default:
                        break;
                }
            }
        }

        private static void AppendStyleRule(StringBuilder builder, ICssStyleRule rule, string scopeId,
            IReadOnlyDictionary<string, string> keyframeMap, int depth)
        {
            var selector = ScopeSelector(rule.SelectorText, scopeId);
            if (selector.Length == 0) return;

            var declarations = RewriteDeclarations(rule.Style?.CssText ?? string.Empty, keyframeMap);
            if (declarations.Length == 0) return;

            AppendIndent(builder, depth);
            builder.Append(selector).Append(" { ").Append(declarations).Append(" }\n");
        }

        private static void AppendGroupingRule(StringBuilder builder, ICssGroupingRule rule, string keyword,
            string? prelude, string scopeId, IReadOnlyDictionary<string, string> keyframeMap, int depth)
        {
            AppendIndent(builder, depth);
            builder.Append(keyword);
            if (!string.IsNullOrWhiteSpace(prelude))
                builder.Append(' ').Append(prelude.Trim());
            builder.Append(" {\n");
            AppendRules(builder, rule.Rules, scopeId, keyframeMap, depth + 1);
            AppendIndent(builder, depth);
            builder.Append("}\n");
        }

        private static void AppendKeyframes(StringBuilder builder, ICssKeyframesRule rule,
            IReadOnlyDictionary<string, string> keyframeMap, int depth)
        {
            if (string.IsNullOrWhiteSpace(rule.Name)) return;
            var name = keyframeMap.TryGetValue(rule.Name, out var scoped) ? scoped : rule.Name;

            AppendIndent(builder, depth);
            builder.Append("@keyframes ").Append(name).Append(" {\n");
            foreach (var child in rule.Rules)
            {
                if (child is not ICssKeyframeRule keyframe) continue;
                var declarations = RewriteDeclarations(keyframe.Style?.CssText ?? string.Empty, keyframeMap);
                if (declarations.Length == 0) continue;
                AppendIndent(builder, depth + 1);
                builder.Append(keyframe.KeyText).Append(" { ").Append(declarations).Append(" }\n");
            }
            AppendIndent(builder, depth);
            builder.Append("}\n");
        }

        private static string PrefixLayerName(string name, string scopeId)
        {
            // 层名可以是点分的嵌套名，前缀加在最外层即可隔离到本消息作用域。
            var trimmed = name.Trim();
            var safe = new StringBuilder(trimmed.Length);
            foreach (var c in trimmed)
                safe.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
            return $"hs-{scopeId}-{safe}";
        }

        private static string ScopeSelector(string selectorList, string scopeId)
        {
            if (string.IsNullOrWhiteSpace(selectorList)) return string.Empty;

            var prefix = $"[data-html-scope=\"{scopeId}\"]";
            var builder = new StringBuilder(selectorList.Length + 32);
            foreach (var rawSelector in SplitTopLevel(selectorList, ','))
            {
                var selector = rawSelector.Trim();
                if (selector.Length == 0) continue;
                if (selector[0] == '@') continue;

                // 节点可能被执行多次：先剥掉已有的作用域前缀，再按本次作用域重新加一次，
                // 避免出现 [scope][scope] 这样的嵌套前缀导致样式失效。
                var stripped = StripExistingScopePrefix(selector);
                var scoped = stripped.Length == 0
                    ? prefix
                    : ScopeSingleSelector(stripped, prefix);
                if (scoped.Length == 0) continue;
                if (builder.Length > 0) builder.Append(", ");
                builder.Append(scoped);
            }

            return builder.ToString();
        }

        private static string StripExistingScopePrefix(string selector)
        {
            var current = selector.Trim();
            while (true)
            {
                var match = ExistingScopePrefixPattern.Match(current);
                if (!match.Success) return current;
                current = current[match.Length..].TrimStart();
            }
        }

        private static string ScopeSingleSelector(string selector, string prefix)
        {
            var remainder = StripRootPrefix(selector, out var strippedRoot);
            if (!strippedRoot)
            {
                // 顶层相对选择器 + / ~ 是无效的，若直接拼到作用域前缀后面会变成
                // 选中作用域容器的兄弟节点（越出消息），因此直接丢弃。
                if (selector[0] is '+' or '~') return string.Empty;
                return $"{prefix} {selector}";
            }

            var hadLeadingWhitespace = remainder.Length > 0 && char.IsWhiteSpace(remainder[0]);
            remainder = remainder.TrimStart();
            if (remainder.Length == 0) return prefix;
            if (remainder[0] is '+' or '~')
                return string.Empty;
            if (hadLeadingWhitespace || remainder[0] == '>')
                return $"{prefix} {remainder}";
            // body.dark / :root[data-x] 这类挂在根元素自身上的选择器映射到作用域容器本身；
            // 容器没有这些类名时自然不会命中，也不会外泄到真正的 body / :root。
            return $"{prefix}{remainder}";
        }

        /// <summary>
        /// 把开头的 html / body / :root 去掉并规范化。常见片段写法（body { ... }、
        /// :root { --x: ... }）映射到作用域容器本身，而不是真正的全页根元素。
        /// </summary>
        private static string StripRootPrefix(string selector, out bool matched)
        {
            matched = false;
            var position = 0;
            while (position < selector.Length)
            {
                var candidate = selector.Substring(position);
                var match = RootSelectorPattern.Match(candidate);
                if (!match.Success) break;

                matched = true;
                position += match.Length;

                var whitespace = 0;
                while (position + whitespace < selector.Length &&
                       char.IsWhiteSpace(selector[position + whitespace]))
                    whitespace++;

                if (whitespace > 0 && position + whitespace < selector.Length &&
                    RootSelectorPattern.IsMatch(selector.Substring(position + whitespace)))
                {
                    position += whitespace;
                    continue;
                }

                break;
            }

            return matched ? selector.Substring(position) : selector;
        }

        public static string RewriteDeclarations(string declarations,
            IReadOnlyDictionary<string, string> keyframeMap)
        {
            if (string.IsNullOrWhiteSpace(declarations)) return string.Empty;
            if (keyframeMap.Count == 0) return declarations.Trim();

            var builder = new StringBuilder(declarations.Length + 16);
            foreach (var part in SplitTopLevel(declarations, ';'))
            {
                var declaration = part.Trim();
                if (declaration.Length == 0) continue;

                var colon = declaration.IndexOf(':');
                if (colon <= 0)
                {
                    if (builder.Length > 0) builder.Append(' ');
                    builder.Append(declaration).Append(';');
                    continue;
                }

                var property = declaration[..colon].Trim();
                var value = declaration[(colon + 1)..].Trim();
                if (IsAnimationProperty(property))
                    value = RewriteAnimationValue(value, keyframeMap);

                if (builder.Length > 0) builder.Append(' ');
                builder.Append(property).Append(": ").Append(value).Append(';');
            }

            return builder.ToString().TrimEnd(';', ' ');
        }

        public static string RewriteInlineStyle(string style,
            IReadOnlyDictionary<string, string> keyframeMap)
        {
            if (string.IsNullOrEmpty(style) || keyframeMap.Count == 0) return style;

            var builder = new StringBuilder(style.Length + 16);
            var changed = false;
            foreach (var part in SplitTopLevel(style, ';'))
            {
                var declaration = part.Trim();
                if (declaration.Length == 0) continue;

                var colon = declaration.IndexOf(':');
                if (colon <= 0)
                {
                    builder.Append(declaration).Append("; ");
                    continue;
                }

                var property = declaration[..colon].Trim();
                var value = declaration[(colon + 1)..].Trim();
                if (IsAnimationProperty(property))
                {
                    var rewritten = RewriteAnimationValue(value, keyframeMap);
                    if (!string.Equals(rewritten, value, StringComparison.Ordinal)) changed = true;
                    value = rewritten;
                }

                builder.Append(property).Append(": ").Append(value).Append("; ");
            }

            return changed ? builder.ToString().TrimEnd(';', ' ') : style;
        }

        private static bool IsAnimationProperty(string property)
        {
            var name = property.Trim().ToLowerInvariant();
            return name is "animation" or "animation-name"
                or "-webkit-animation" or "-webkit-animation-name"
                or "-moz-animation" or "-moz-animation-name";
        }

        private static string RewriteAnimationValue(string value,
            IReadOnlyDictionary<string, string> keyframeMap)
        {
            if (string.IsNullOrEmpty(value)) return value;

            var builder = new StringBuilder(value.Length + 8);
            var index = 0;
            while (index < value.Length)
            {
                var c = value[index];
                if (c is '"' or '\'')
                {
                    var end = SkipQuoted(value, index);
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (c == '/' && index + 1 < value.Length && value[index + 1] == '*')
                {
                    var end = value.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? value.Length : end + 2;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (IsIdentifierStart(c))
                {
                    var start = index;
                    index++;
                    while (index < value.Length && IsIdentifierPart(value[index])) index++;
                    var token = value.Substring(start, index - start);
                    if (keyframeMap.TryGetValue(token, out var scoped))
                        builder.Append(scoped);
                    else
                        builder.Append(token);
                    continue;
                }

                builder.Append(c);
                index++;
            }

            return builder.ToString();
        }

        private static bool IsIdentifierStart(char c) =>
            c == '_' || c == '-' || char.IsLetter(c) || c > 127;

        private static bool IsIdentifierPart(char c) =>
            IsIdentifierStart(c) || char.IsDigit(c);

        private static int SkipQuoted(string text, int start)
        {
            var quote = text[start];
            var index = start + 1;
            while (index < text.Length)
            {
                if (text[index] == '\\')
                {
                    index += 2;
                    continue;
                }
                if (text[index] == quote) return index + 1;
                index++;
            }

            return text.Length;
        }

        private static IEnumerable<string> SplitTopLevel(string text, char separator)
        {
            var start = 0;
            var parenDepth = 0;
            var bracketDepth = 0;
            var braceDepth = 0;
            var quote = '\0';
            for (var index = 0; index < text.Length; index++)
            {
                var c = text[index];
                if (quote != '\0')
                {
                    if (c == '\\') { index++; continue; }
                    if (c == quote) quote = '\0';
                    continue;
                }

                if (c is '"' or '\'')
                {
                    quote = c;
                    continue;
                }
                if (c == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    index = end < 0 ? text.Length : end + 1;
                    continue;
                }

                switch (c)
                {
                    case '(': parenDepth++; break;
                    case ')': if (parenDepth > 0) parenDepth--; break;
                    case '[': bracketDepth++; break;
                    case ']': if (bracketDepth > 0) bracketDepth--; break;
                    case '{': braceDepth++; break;
                    case '}': if (braceDepth > 0) braceDepth--; break;
                    default:
                        if (c == separator && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
                        {
                            yield return text.Substring(start, index - start);
                            start = index + 1;
                        }
                        break;
                }
            }

            if (start <= text.Length)
                yield return text.Substring(start);
        }

        private static string ExtractAtKeyword(string cssText)
        {
            if (string.IsNullOrEmpty(cssText) || cssText[0] != '@') return string.Empty;
            var index = 1;
            while (index < cssText.Length &&
                   (char.IsLetterOrDigit(cssText[index]) || cssText[index] is '-' or '_'))
                index++;
            return cssText[..index];
        }

        private static string GetPrelude(string atKeyword, string cssText)
        {
            if (string.IsNullOrEmpty(atKeyword) || cssText.Length <= atKeyword.Length) return string.Empty;
            var start = atKeyword.Length;
            var index = start;
            var parenDepth = 0;
            var bracketDepth = 0;
            var quote = '\0';
            while (index < cssText.Length)
            {
                var c = cssText[index];
                if (quote != '\0')
                {
                    if (c == '\\') { index += 2; continue; }
                    if (c == quote) quote = '\0';
                    index++;
                    continue;
                }

                if (c is '"' or '\'') { quote = c; index++; continue; }
                switch (c)
                {
                    case '(': parenDepth++; break;
                    case ')': if (parenDepth > 0) parenDepth--; break;
                    case '[': bracketDepth++; break;
                    case ']': if (bracketDepth > 0) bracketDepth--; break;
                    case '{' when parenDepth == 0 && bracketDepth == 0:
                        return cssText.Substring(start, index - start).Trim();
                }
                index++;
            }

            return string.Empty;
        }

        private static void AppendIndent(StringBuilder builder, int depth)
        {
            for (var i = 0; i < depth; i++) builder.Append("  ");
        }

        public static string SanitizeStyleText(string css)
        {
            // 防止内容里的字符串把 <style> 提前闭合，从而变成可执行标签。
            return css.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);
        }
    }
}
