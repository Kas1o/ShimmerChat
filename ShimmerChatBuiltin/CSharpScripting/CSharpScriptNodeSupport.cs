using Microsoft.CodeAnalysis.Scripting;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.CSharpScripting
{
    internal static class CSharpScriptNodeSupport
    {
        private static readonly string[] DefaultImports =
        [
            .. CSharpScriptRunner.BaseImports,
            "ShimmerChatBuiltin.CSharpScripting"
        ];

        public static ScriptOptions BuildOptions(string? usings)
        {
            var extraImports = CSharpScriptRunner.ParseImports(usings);
            return CSharpScriptRunner.CreateOptions(DefaultImports.Concat(extraImports));
        }

        public static string CompileErrorMessage(ILocService loc, CSharpScriptCompilation compilation) =>
            loc.Format("node_err.csharp_script_compile_failed", compilation.ErrorMessage ?? "");

        public static string RuntimeErrorMessage(ILocService loc, Exception ex) =>
            loc.Format("node_err.csharp_script_runtime_failed", ex.Message);
    }
}
