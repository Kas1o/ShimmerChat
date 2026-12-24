using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ShimmerChatBuiltin.CSharpScripting
{
    /// <summary>
    /// 预处理后的脚本源码。<see cref="FallbackCode"/> 仅在末表达式是 void 时使用：
    /// 把末表达式移入代码块后不能再直接写成 <c>return expr;</c>，需要退回普通表达式语句。
    /// </summary>
    internal sealed record PreparedCSharpScript(string PrimaryCode, string? FallbackCode)
    {
        public bool HasFallback => FallbackCode != null;
    }

    /// <summary>
    /// Roslyn Scripting 的语法解析器在脚本顶层会把 <c>using var</c> 的 <c>using</c>
    /// 当成 using 指令，导致顶层 using 声明总是编译失败（<c>using (var ...) { }</c> 与
    /// 嵌套块内的 <c>using var</c> 不受影响）。
    /// <para>
    /// 本类在有顶层 using 声明时，把可执行语句移到脚本顶层的块里，让它们按普通方法体的
    /// using 声明语法解析；块内的 <c>return</c> 会返回脚本结果，作用域结束时仍会释放资源。
    /// 使用指令、类型声明保持在外层，字段/方法按同等语义转换为局部声明/局部函数。
    /// 没有顶层 using 声明时原样返回，不改变既有脚本的编译方式。
    /// </para>
    /// </summary>
    internal static class CSharpScriptPreprocessor
    {
        public static PreparedCSharpScript Prepare(string code)
        {
            // 绝大多数脚本没有 using 关键字；避免为它们多做一次语法解析。
            if (!code.Contains("using", StringComparison.Ordinal))
                return new PreparedCSharpScript(code, null);

            var regularRoot = CSharpSyntaxTree.ParseText(
                    code,
                    CSharpParseOptions.Default.WithKind(SourceCodeKind.Regular))
                .GetCompilationUnitRoot();

            var usingDeclarationsByEnd = new Dictionary<int, LocalDeclarationStatementSyntax>();
            var maskedChars = code.ToCharArray();

            foreach (var member in regularRoot.Members)
            {
                if (member is not GlobalStatementSyntax { Statement: LocalDeclarationStatementSyntax declaration })
                    continue;

                if (!declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
                    continue;

                usingDeclarationsByEnd[declaration.Span.End] = declaration;
                MaskUsingDeclaration(maskedChars, declaration);
            }

            if (usingDeclarationsByEnd.Count == 0)
                return new PreparedCSharpScript(code, null);

            // 把顶层 using 声明整条遮成独立占位语句后，Script 解析器才能继续分类其余成员
            // （方法、类型、字段、全局语句）；所有 Span 仍与原始代码一一对应。
            var scriptRoot = CSharpSyntaxTree.ParseText(
                    new string(maskedChars),
                    CSharpParseOptions.Default.WithKind(SourceCodeKind.Script))
                .GetCompilationUnitRoot();

            var primary = Rewrite(code, scriptRoot, usingDeclarationsByEnd, captureReturnValue: true);
            var fallback = Rewrite(code, scriptRoot, usingDeclarationsByEnd, captureReturnValue: false);

            return new PreparedCSharpScript(primary, string.Equals(primary, fallback, StringComparison.Ordinal) ? null : fallback);
        }

        private static string Rewrite(
            string code,
            CompilationUnitSyntax scriptRoot,
            Dictionary<int, LocalDeclarationStatementSyntax> usingDeclarationsByEnd,
            bool captureReturnValue)
        {
            var header = new StringBuilder();
            foreach (var externAlias in scriptRoot.Externs)
                AppendOriginal(header, code, externAlias);
            foreach (var usingDirective in scriptRoot.Usings)
                AppendOriginal(header, code, usingDirective);

            var outside = new StringBuilder();
            var bodyParts = new List<string>();
            SyntaxNode? firstBodyNode = null;
            var lastMemberIndex = scriptRoot.Members.Count - 1;

            for (var i = 0; i < scriptRoot.Members.Count; i++)
            {
                var member = scriptRoot.Members[i];

                if (usingDeclarationsByEnd.TryGetValue(member.Span.End, out var usingDeclaration)
                    && member.Span.Start >= usingDeclaration.Span.Start)
                {
                    firstBodyNode ??= usingDeclaration;
                    bodyParts.Add(Original(code, usingDeclaration));
                    continue;
                }

                switch (member)
                {
                    case GlobalStatementSyntax global:
                        firstBodyNode ??= global;
                        if (i == lastMemberIndex
                            && global.Statement is ExpressionStatementSyntax expressionStatement
                            && expressionStatement.SemicolonToken.IsMissing)
                        {
                            bodyParts.Add(RewriteFinalExpression(code, global, expressionStatement, captureReturnValue));
                        }
                        else
                        {
                            bodyParts.Add(Original(code, global));
                        }
                        break;

                    case FieldDeclarationSyntax field:
                        if (field.AttributeLists.Count > 0)
                        {
                            // 带特性的脚本字段无法直接变成局部变量，保留为脚本成员。
                            AppendOriginal(outside, code, field);
                            break;
                        }

                        firstBodyNode ??= field;
                        bodyParts.Add(RewriteFieldAsLocal(code, field));
                        break;

                    case MethodDeclarationSyntax method when CanBecomeLocalFunction(method):
                        firstBodyNode ??= method;
                        bodyParts.Add(RewriteMethodAsLocalFunction(code, method));
                        break;

                    default:
                        AppendOriginal(outside, code, member);
                        break;
                }
            }

            var bodyText = string.Concat(bodyParts);
            var prefix = string.Empty;

            // 根级前导注释/指令原本挂在第一个可执行节点上；不能把它们一起放进块里。
            if (header.Length == 0 && outside.Length == 0 && firstBodyNode != null)
            {
                var leading = firstBodyNode.GetLeadingTrivia().ToFullString();
                if (leading.Length > 0 && bodyText.StartsWith(leading, StringComparison.Ordinal))
                {
                    prefix = leading;
                    bodyText = bodyText[leading.Length..];
                }
            }

            var result = new StringBuilder(prefix);
            result.Append(header);
            result.Append(outside);
            result.Append("{\n");
            result.Append(bodyText);
            if (bodyText.Length > 0 && bodyText[^1] != '\n')
                result.Append('\n');
            result.Append("}\n");
            result.Append(scriptRoot.EndOfFileToken.ToFullString());
            return result.ToString();
        }

        private static string RewriteFinalExpression(
            string code,
            GlobalStatementSyntax global,
            ExpressionStatementSyntax expressionStatement,
            bool captureReturnValue)
        {
            var expression = expressionStatement.Expression;
            var builder = new StringBuilder();

            builder.Append(global.GetLeadingTrivia().ToFullString());
            if (captureReturnValue)
                builder.Append("return ");

            builder.Append(code, expression.Span.Start, expression.Span.Length);
            builder.Append(';');
            // 末尾注释/换行原本挂在表达式最后一个 token 上，放在分号后避免注释掉分号。
            builder.Append(expression.GetTrailingTrivia().ToFullString());
            builder.Append(expressionStatement.GetTrailingTrivia().ToFullString());
            return builder.ToString();
        }

        private static string RewriteFieldAsLocal(string code, FieldDeclarationSyntax field)
        {
            var builder = new StringBuilder(field.GetLeadingTrivia().ToFullString());
            if (field.Modifiers.Any(SyntaxKind.ConstKeyword))
                builder.Append("const ");

            builder.Append(code, field.Declaration.Span.Start, field.Declaration.Span.Length);
            builder.Append(';');
            builder.Append(field.GetTrailingTrivia().ToFullString());
            return builder.ToString();
        }

        private static bool CanBecomeLocalFunction(MethodDeclarationSyntax method)
        {
            // 扩展方法不能转为局部函数（this 参数），带虚/重写等脚本成员修饰符的也保持原样。
            if (method.ParameterList.Parameters.Any(p => p.Modifiers.Any(SyntaxKind.ThisKeyword)))
                return false;

            foreach (var modifier in method.Modifiers)
            {
                if (modifier.IsKind(SyntaxKind.PublicKeyword)
                    || modifier.IsKind(SyntaxKind.PrivateKeyword)
                    || modifier.IsKind(SyntaxKind.ProtectedKeyword)
                    || modifier.IsKind(SyntaxKind.InternalKeyword)
                    || modifier.IsKind(SyntaxKind.StaticKeyword)
                    || modifier.IsKind(SyntaxKind.AsyncKeyword)
                    || modifier.IsKind(SyntaxKind.UnsafeKeyword))
                {
                    continue;
                }

                return false;
            }

            return true;
        }

        private static string RewriteMethodAsLocalFunction(string code, MethodDeclarationSyntax method)
        {
            var fullStart = method.FullSpan.Start;
            var removed = method.Modifiers
                .Where(m => m.IsKind(SyntaxKind.PublicKeyword)
                            || m.IsKind(SyntaxKind.PrivateKeyword)
                            || m.IsKind(SyntaxKind.ProtectedKeyword)
                            || m.IsKind(SyntaxKind.InternalKeyword))
                .Select(m => (Start: m.Span.Start - fullStart, m.Span.Length))
                .OrderBy(r => r.Start)
                .ToList();

            var original = Original(code, method);
            if (removed.Count == 0)
                return original;

            var builder = new StringBuilder(original.Length);
            var position = 0;
            foreach (var (start, length) in removed)
            {
                builder.Append(original, position, start - position);
                position = start + length;
            }

            builder.Append(original, position, original.Length - position);
            return builder.ToString();
        }

        private static void AppendOriginal(StringBuilder builder, string code, SyntaxNode node)
        {
            builder.Append(Original(code, node));
        }

        private static string Original(string code, SyntaxNode node) =>
            code.Substring(node.FullSpan.Start, node.FullSpan.Length);

        private static void MaskUsingDeclaration(char[] chars, LocalDeclarationStatementSyntax declaration)
        {
            var span = declaration.Span;
            if (span.IsEmpty)
                return;

            for (var i = span.Start; i < span.End; i++)
            {
                // 保留换行，避免遮词改变行号和预处理指令的位置。
                if (chars[i] == '\n' || chars[i] == '\r')
                    continue;
                chars[i] = ' ';
            }

            // 在语句末尾留下一个合法表达式语句 `0;`，让 Script 解析器把它分成独立成员
            // （空语句在类型声明之后会被并进前一个成员）。不改变换行，Span 仍对齐。
            var semicolon = LastNonNewline(chars, span.Start, span.End - 1);
            chars[semicolon] = ';';
            var literal = LastNonNewline(chars, span.Start, semicolon - 1);
            chars[literal] = '0';
        }

        private static int LastNonNewline(char[] chars, int start, int index)
        {
            while (index > start && (chars[index] == '\n' || chars[index] == '\r'))
                index--;
            return index;
        }
    }
}
