using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;

namespace ShimmerChatBuiltin.Misc.Node.Render
{
    internal sealed record HtmlSanitizeConfig(
        bool AllowStyleTags,
        bool AllowInlineStyles,
        bool AllowDataImages);

    /// <summary>
    /// 消息 HTML 的安全清理实现。
    ///
    /// 处理分三步：先把 &lt;pre&gt; / &lt;code&gt; 区域原样保护起来（安全的代码片段
    /// 一个字节都不改，避免误伤代码展示与高亮 span）；再用 HtmlSanitizer 做标签、属性、
    /// URL 与内联 CSS 清理；最后把 &lt;style&gt; 里的规则限定到本次渲染独有的作用域，
    /// 并把内容包进带作用域标记的容器。
    /// </summary>
    internal static class HtmlContentSanitizer
    {
        private static readonly ConcurrentDictionary<HtmlSanitizeConfig, HtmlSanitizer> Sanitizers = new();
        private static readonly Regex SafeDataImagePattern = new(
            @"\Adata:image/(?:png|jpe?g|gif|webp|bmp|avif);base64,[a-z0-9+/=\s]+\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly string[] MathMlTags =
        [
            "math", "semantics", "annotation", "mrow", "mi", "mo", "mn", "ms", "mtext",
            "mspace", "msqrt", "mroot", "mfrac", "msup", "msub", "msubsup", "munder",
            "mover", "munderover", "mtable", "mtr", "mtd", "mlabeledtr", "mstyle",
            "mpadded", "mphantom", "menclose", "mmultiscripts", "mprescripts", "none",
            "mglyph", "merror", "mfenced"
        ];

        private static readonly string[] MathMlAttributes =
        [
            "xmlns", "encoding", "alt", "display", "displaystyle", "scriptlevel",
            "mathvariant", "mathcolor", "mathbackground", "mathsize", "dir",
            "largeop", "movablelimits", "stretchy", "fence", "separator", "lspace",
            "rspace", "minsize", "maxsize", "symmetric", "accent", "accentunder",
            "linethickness", "columnalign", "columnlines", "columnspacing",
            "columnspan", "rowalign", "rowlines", "rowspacing", "rowspan",
            "notation", "open", "close", "separators", "width", "height", "depth",
            "voffset", "linebreak", "valign", "title", "href", "src", "style",
            "class", "aria-hidden", "role"
        ];

        // KStyleMath 的 KatexHtml 形态会用内联 SVG 画 stretchy 符号；只放行绘制所需的
        // 元素与属性，不放行 foreignObject / use / animate / 事件处理器。
        private static readonly string[] SafeSvgTags =
        [
            "svg", "path", "line", "rect", "circle", "ellipse", "polygon", "polyline",
            "g", "defs"
        ];

        private static readonly string[] SafeSvgAttributes =
        [
            "xmlns", "viewBox", "preserveAspectRatio", "width", "height", "x", "y",
            "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry", "d", "points",
            "fill", "fill-rule", "clip-rule", "stroke", "stroke-width",
            "stroke-linecap", "stroke-linejoin", "stroke-dasharray", "opacity",
            "transform", "style", "class", "focusable", "aria-hidden", "role"
        ];

        public static string Sanitize(string html, HtmlSanitizeConfig config)
        {
            var sanitizer = GetSanitizer(config);
            var protectedHtml = CodeRegionProtector.Protect(html, out var regions);
            var sanitizedWithTokens = sanitizer.Sanitize(protectedHtml);
            var htmlWithCode = RestoreCodeRegions(sanitizedWithTokens, regions, config);

            if (!config.AllowStyleTags ||
                htmlWithCode.IndexOf("<style", StringComparison.OrdinalIgnoreCase) < 0)
                return htmlWithCode;

            return IsolateCss(htmlWithCode);
        }

        private static string RestoreCodeRegions(string sanitizedWithTokens,
            IReadOnlyList<CodeRegion> regions, HtmlSanitizeConfig config)
        {
            if (regions.Count == 0) return sanitizedWithTokens;

            var result = sanitizedWithTokens;
            var strictSanitizer = GetSanitizer(config with { AllowStyleTags = false });
            foreach (var region in regions)
            {
                var replacement = region.IsSafeRawCode
                    ? region.Raw
                    : strictSanitizer.Sanitize(region.Raw);
                result = result.Replace(region.Token, replacement, StringComparison.Ordinal);
            }

            return result;
        }

        private static string IsolateCss(string html)
        {
            // 直接解析片段时，开头的 <style> 会被 HTML 解析器放进 head，导致 body 里
            // 找不到样式表；显式包进 body 保证所有顶层节点都留在 body 内。
            var document = new HtmlParser().ParseDocument(
                "<!DOCTYPE html><html><body>" + html + "</body></html>");
            var body = document.Body;
            if (body is null) return html;

            // 本节点重复执行时，识别自己上一轮生成的容器并复用作用域 id、去掉外层
            // 容器，保证输出收敛到同一份结果；容器内部的样式仍会完整经过清理与重写。
            var container = FindExistingScopeContainer(body, out var existingScopeId);
            var styleElements = container.QuerySelectorAll("style").OfType<IElement>().ToList();
            if (styleElements.Count == 0) return html;

            var scopeId = existingScopeId ?? ComputeScopeId(html);
            var parser = CssScopeRewriter.CreateParser();
            var sheets = new List<(IElement Element, ICssStyleSheet Sheet)>(styleElements.Count);
            var keyframeNames = new List<string>();

            foreach (var element in styleElements)
            {
                var sheet = parser.ParseStyleSheet(element.TextContent);
                sheets.Add((element, sheet));
                CssScopeRewriter.CollectKeyframeNames(sheet, keyframeNames);
            }

            var keyframeMap = CssScopeRewriter.BuildKeyframeMap(keyframeNames, scopeId);
            var keptStyles = 0;
            foreach (var (element, sheet) in sheets)
            {
                var scoped = CssScopeRewriter.ScopeStyleSheet(sheet, scopeId, keyframeMap);
                scoped = CssScopeRewriter.SanitizeStyleText(scoped);
                if (string.IsNullOrWhiteSpace(scoped))
                {
                    element.Parent?.RemoveChild(element);
                    continue;
                }

                element.TextContent = scoped;
                keptStyles++;
            }

            if (keptStyles == 0)
                return container.InnerHtml;

            if (keyframeMap.Count > 0)
            {
                foreach (var element in container.QuerySelectorAll("[style]").OfType<IElement>())
                {
                    var style = element.GetAttribute("style");
                    if (style is null) continue;
                    var rewritten = CssScopeRewriter.RewriteInlineStyle(style, keyframeMap);
                    if (!string.Equals(style, rewritten, StringComparison.Ordinal))
                        element.SetAttribute("style", rewritten);
                }
            }

            // style 元素的内容在序列化时原样输出；上面已转义 </style，避免逃逸出原始文本元素。
            var innerHtml = container.InnerHtml;
            var builder = new StringBuilder(innerHtml.Length + 192);
            builder.Append("<div class=\"html-sanitize-scope\" data-html-scope=\"")
                .Append(scopeId)
                .Append("\" style=\"position: relative !important; isolation: isolate !important; contain: layout style !important;\">")
                .Append(innerHtml)
                .Append("</div>");
            return builder.ToString();
        }

        private static IElement FindExistingScopeContainer(IHtmlElement body, out string? scopeId)
        {
            scopeId = null;
            if (body.Children.Length != 1) return body;

            var only = body.Children[0];
            foreach (var node in body.ChildNodes)
            {
                if (node == only) continue;
                if (node.NodeType == NodeType.Text && string.IsNullOrWhiteSpace(node.TextContent))
                    continue;
                return body;
            }

            if (!only.LocalName.Equals("div", StringComparison.OrdinalIgnoreCase) ||
                !only.ClassList.Contains("html-sanitize-scope"))
                return body;

            var attribute = only.GetAttribute("data-html-scope");
            if (string.IsNullOrEmpty(attribute) || attribute.Length > 32 ||
                !attribute.All(Uri.IsHexDigit))
                return body;

            scopeId = attribute.ToLowerInvariant();
            return only;
        }

        private static string ComputeScopeId(string html)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(html));
            return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
        }

        private static HtmlSanitizer GetSanitizer(HtmlSanitizeConfig config)
            => Sanitizers.GetOrAdd(config, CreateSanitizer);

        private static HtmlSanitizer CreateSanitizer(HtmlSanitizeConfig config)
        {
            var options = new HtmlSanitizerOptions
            {
                AllowCssCustomProperties = true,
                AllowDataAttributes = false
            };

            foreach (var field in typeof(PropertyNames).GetFields(
                         BindingFlags.Public | BindingFlags.Static))
            {
                if (field.FieldType == typeof(string) &&
                    field.GetValue(null) is string name && name.Length > 0)
                    options.AllowedCssProperties.Add(name);
            }
            // AngleSharp 的属性目录也包含历史遗留的危险属性，不能原样放行。
            options.AllowedCssProperties.Remove("behavior");
            options.AllowedCssProperties.Remove("-moz-binding");
            options.AllowedCssProperties.Remove("-ms-behavior");
            options.AllowedCssProperties.Remove("-o-link");
            options.AllowedCssProperties.Remove("-o-link-source");

            foreach (var tag in MathMlTags) options.AllowedTags.Add(tag);
            foreach (var attribute in MathMlAttributes) options.AllowedAttributes.Add(attribute);
            foreach (var tag in SafeSvgTags) options.AllowedTags.Add(tag);
            foreach (var attribute in SafeSvgAttributes) options.AllowedAttributes.Add(attribute);

            options.AllowedAttributes.Add("class");
            options.AllowedAttributes.Add("aria-hidden");
            options.AllowedAttributes.Add("aria-label");
            options.AllowedAttributes.Add("aria-describedby");
            options.AllowedAttributes.Add("role");
            // 本节点自己生成的容器标记；重复执行时据此识别并可复用作用域 id。
            options.AllowedAttributes.Add("data-html-scope");

            if (!config.AllowInlineStyles)
                options.AllowedAttributes.Remove("style");

            if (config.AllowStyleTags)
            {
                options.AllowedTags.Add("style");
                options.AllowedAtRules.Add(CssRuleType.Media);
                options.AllowedAtRules.Add(CssRuleType.Supports);
                options.AllowedAtRules.Add(CssRuleType.Keyframes);
                options.AllowedAtRules.Add(CssRuleType.Keyframe);
                options.AllowedAtRules.Add(CssRuleType.Container);
                options.AllowedAtRules.Add(CssRuleType.Layer);
            }

            options.AllowedSchemes.Add("mailto");
            options.AllowedSchemes.Add("tel");
            if (config.AllowDataImages)
                options.AllowedSchemes.Add("data");

            var sanitizer = new HtmlSanitizer(options);
            if (config.AllowDataImages)
                sanitizer.FilterUrl += FilterUrl;
            return sanitizer;
        }

        private static void FilterUrl(object? sender, FilterUrlEventArgs e)
        {
            var url = e.SanitizedUrl;
            if (string.IsNullOrEmpty(url) ||
                !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return;

            // data: 只允许作为内嵌位图加载；data:text/html、data:image/svg+xml 等一律拒绝。
            if (!SafeDataImagePattern.IsMatch(url.Trim()))
                e.SanitizedUrl = null!;
        }
    }

    internal sealed record CodeRegion(string Raw, string Token, bool IsSafeRawCode);

    /// <summary>
    /// 在 HTML 清理前保护 &lt;pre&gt; / &lt;code&gt; 片段。
    ///
    /// 只做标签级扫描（跳过注释、声明和 script/style 等原始文本元素），不解析也不重写
    /// 代码正文。如果代码标签里混入了真实的活动元素（如 &lt;script&gt;），该片段会被
    /// 标记为不安全，随后走正常的 DOM 清理而不是原样恢复。
    /// </summary>
    internal static class CodeRegionProtector
    {
        private static readonly HashSet<string> RawTextTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "textarea", "title", "xmp", "iframe", "noembed",
            "noframes", "plaintext", "noscript"
        };

        private static readonly HashSet<string> SafeCodeTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "pre", "code", "span", "br", "wbr"
        };

        private readonly record struct TagInfo(string Name, bool IsEnd, bool SelfClosing, int End);

        public static string Protect(string html, out List<CodeRegion> regions)
        {
            regions = [];
            StringBuilder? builder = null;
            var copied = 0;
            var index = 0;

            while (index < html.Length)
            {
                var lt = html.IndexOf('<', index);
                if (lt < 0) break;

                if (StartsWith(html, lt, "<!--"))
                {
                    var end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    index = end < 0 ? html.Length : end + 3;
                    continue;
                }

                if (lt + 1 < html.Length && html[lt + 1] is '!' or '?')
                {
                    var end = FindDeclarationEnd(html, lt + 2);
                    index = end;
                    continue;
                }

                var tag = ParseTag(html, lt);
                if (tag is null)
                {
                    index = lt + 1;
                    continue;
                }

                if (!tag.Value.IsEnd &&
                    (tag.Value.Name.Equals("pre", StringComparison.OrdinalIgnoreCase) ||
                     tag.Value.Name.Equals("code", StringComparison.OrdinalIgnoreCase)))
                {
                    var close = FindMatchingClose(html, tag.Value.End + 1, tag.Value.Name);
                    var regionEnd = close >= 0 ? close : html.Length;
                    var raw = html.Substring(lt, regionEnd - lt);
                    var token = $"\uE000HS{Guid.NewGuid():N}_{regions.Count}\uE001";
                    regions.Add(new CodeRegion(raw, token, IsSafeRawCode(raw)));

                    builder ??= new StringBuilder(html.Length + 64);
                    builder.Append(html, copied, lt - copied);
                    builder.Append(token);
                    copied = regionEnd;
                    index = regionEnd;
                    continue;
                }

                if (!tag.Value.IsEnd && !tag.Value.SelfClosing && RawTextTags.Contains(tag.Value.Name))
                {
                    var close = FindRawTextClose(html, tag.Value.End + 1, tag.Value.Name);
                    if (close < 0)
                    {
                        index = html.Length;
                        continue;
                    }
                    var closeTag = ParseTag(html, close);
                    index = closeTag is not null ? closeTag.Value.End + 1 : html.Length;
                    continue;
                }

                index = tag.Value.End + 1;
            }

            if (builder is null) return html;

            builder.Append(html, copied, html.Length - copied);
            return builder.ToString();
        }

        private static bool IsSafeRawCode(string raw)
        {
            var document = new HtmlParser().ParseDocument(raw);
            var body = document.Body;
            if (body is null) return false;

            foreach (var node in body.DescendantsAndSelf())
            {
                if (node == body) continue;
                if (node is IElement element)
                {
                    if (!SafeCodeTags.Contains(element.LocalName) &&
                        !SafeCodeTags.Contains(element.TagName))
                        return false;

                    foreach (var attribute in element.Attributes)
                    {
                        if (!attribute.Name.Equals("class", StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (attribute.Value.Contains("</", StringComparison.Ordinal))
                            return false;
                    }
                    continue;
                }

                if (node.NodeType == NodeType.Text) continue;
                // 注释、doctype 等非文本节点在清理时会被移除，不能原样保留。
                return false;
            }

            return true;
        }

        private static TagInfo? ParseTag(string html, int start)
        {
            if (start + 1 >= html.Length || html[start] != '<') return null;
            var index = start + 1;
            var isEnd = false;
            if (html[index] == '/')
            {
                isEnd = true;
                index++;
            }

            var nameStart = index;
            if (index >= html.Length || !char.IsLetter(html[index])) return null;
            while (index < html.Length &&
                   (char.IsLetterOrDigit(html[index]) || html[index] is '-' or '_' or ':'))
                index++;
            var name = html.Substring(nameStart, index - nameStart);

            var quote = '\0';
            var selfClosing = false;
            for (; index < html.Length; index++)
            {
                var c = html[index];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                    continue;
                }

                if (c is '"' or '\'')
                {
                    quote = c;
                    continue;
                }

                if (c == '>')
                {
                    if (index > start && html[index - 1] == '/') selfClosing = true;
                    return new TagInfo(name, isEnd, selfClosing, index);
                }
            }

            return null;
        }

        private static int FindMatchingClose(string html, int start, string tagName)
        {
            var depth = 1;
            var index = start;
            while (index < html.Length)
            {
                var lt = html.IndexOf('<', index);
                if (lt < 0) return -1;

                if (StartsWith(html, lt, "<!--"))
                {
                    var end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    index = end < 0 ? html.Length : end + 3;
                    continue;
                }

                if (lt + 1 < html.Length && html[lt + 1] is '!' or '?')
                {
                    index = FindDeclarationEnd(html, lt + 2);
                    continue;
                }

                var tag = ParseTag(html, lt);
                if (tag is null)
                {
                    index = lt + 1;
                    continue;
                }

                if (!tag.Value.IsEnd && !tag.Value.SelfClosing && RawTextTags.Contains(tag.Value.Name))
                {
                    var close = FindRawTextClose(html, tag.Value.End + 1, tag.Value.Name);
                    if (close < 0) return -1;
                    var closeTag = ParseTag(html, close);
                    index = closeTag is not null ? closeTag.Value.End + 1 : html.Length;
                    continue;
                }

                if (tag.Value.Name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (tag.Value.IsEnd)
                    {
                        depth--;
                        if (depth == 0) return tag.Value.End + 1;
                    }
                    else if (!tag.Value.SelfClosing)
                    {
                        depth++;
                    }
                }

                index = tag.Value.End + 1;
            }

            return -1;
        }

        private static int FindRawTextClose(string html, int start, string tagName)
        {
            var index = start;
            while (index < html.Length)
            {
                var lt = html.IndexOf("</", index, StringComparison.Ordinal);
                if (lt < 0) return -1;
                var nameStart = lt + 2;
                var nameEnd = nameStart + tagName.Length;
                if (nameEnd <= html.Length &&
                    string.Compare(html, nameStart, tagName, 0, tagName.Length,
                        StringComparison.OrdinalIgnoreCase) == 0 &&
                    (nameEnd == html.Length || char.IsWhiteSpace(html[nameEnd]) ||
                     html[nameEnd] is '>' or '/'))
                    return lt;
                index = lt + 2;
            }

            return -1;
        }

        private static int FindDeclarationEnd(string html, int start)
        {
            var gt = html.IndexOf('>', start);
            return gt < 0 ? html.Length : gt + 1;
        }

        private static bool StartsWith(string html, int index, string value)
            => index + value.Length <= html.Length &&
               string.Compare(html, index, value, 0, value.Length, StringComparison.Ordinal) == 0;
    }
}
