using System.Text;

namespace ShimmerChatLib
{
    /// <summary>
    /// UTF-16 文本边界处理。
    /// <para>
    /// .NET 字符串允许出现未配对的代理项（例如外部文本按 UTF-16 码元截断时切开了 emoji），
    /// 但这类字符串不是合法的 Unicode 标量序列，无法编码为 UTF-8 / BSON。
    /// 这里只替换未配对的代理项为 U+FFFD，所有合法文本（包括完整的代理对）保持原样。
    /// </para>
    /// </summary>
    public static class UnicodeText
    {
        public const char ReplacementCharacter = '\uFFFD';

        /// <summary>
        /// 把未配对的 UTF-16 代理项替换为 U+FFFD，并返回替换后的文本。
        /// 没有未配对代理项时返回原字符串实例。
        /// </summary>
        public static string ReplaceUnpairedSurrogates(string text)
            => ReplaceUnpairedSurrogates(text, out _);

        /// <summary>
        /// 把未配对的 UTF-16 代理项替换为 U+FFFD，并通过 <paramref name="replacedCount"/>
        /// 报告替换了多少个代理项；调用方负责在发生替换时记录告警。
        /// </summary>
        public static string ReplaceUnpairedSurrogates(string text, out int replacedCount)
        {
            ArgumentNullException.ThrowIfNull(text);
            replacedCount = 0;
            StringBuilder? builder = null;

            for (int i = 0; i < text.Length; i++)
            {
                char current = text[i];
                if (char.IsHighSurrogate(current))
                {
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        if (builder != null)
                        {
                            builder.Append(current);
                            builder.Append(text[i + 1]);
                        }
                        i++;
                        continue;
                    }

                    replacedCount++;
                    builder ??= CreateBuilder(text, i);
                    builder.Append(ReplacementCharacter);
                    continue;
                }

                if (char.IsLowSurrogate(current))
                {
                    replacedCount++;
                    builder ??= CreateBuilder(text, i);
                    builder.Append(ReplacementCharacter);
                    continue;
                }

                builder?.Append(current);
            }

            return builder?.ToString() ?? text;
        }

        private static StringBuilder CreateBuilder(string text, int replacementIndex)
            => new StringBuilder(text.Length, text.Length + 4).Append(text, 0, replacementIndex);
    }
}
