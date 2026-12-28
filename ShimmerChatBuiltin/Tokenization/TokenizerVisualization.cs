using System.Text;

namespace ShimmerChatBuiltin.Tokenization
{
    /// <summary>编码结果中的一个 Token，保留可视化与详情展示所需的信息。</summary>
    internal sealed record TokenViewItem(
        int Index,
        uint Id,
        string Token,
        int Start,
        int End,
        bool IsSpecial,
        uint? WordIndex)
    {
        public bool IsZeroWidth => End <= Start;
    }

    /// <summary>原文高亮的一段连续文本；TokenIndex 为空表示不属于任何 Token。</summary>
    internal sealed record TokenTextSegment(string Text, int? TokenIndex, bool IsSpecial);

    internal sealed record TokenVisualization(
        IReadOnlyList<TokenTextSegment> Segments,
        bool HasZeroWidthTokens)
    {
        public static TokenVisualization Empty { get; } = new([], false);
    }

    internal static class TokenizerVisualization
    {
        /// <summary>
        /// 把库返回的 Token 展示文本转成可见形式：空格、换行和制表符用可见符号表示，
        /// 避免 Token 卡片看起来是空白。
        /// </summary>
        public static string ToVisibleTokenText(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var builder = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                builder.Append(ch switch
                {
                    ' ' => '␠',
                    '\n' => '↵',
                    '\r' => '␍',
                    '\t' => '⇥',
                    _ => ch
                });
            }

            return builder.ToString();
        }

        /// <summary>
        /// 把 Token 的起止偏移映射回原文。区间按原文长度裁剪；重叠区间由先出现的 Token 占位，
        /// 零宽 Token（常见于特殊 Token）不产生原文片段，只在 Token 列表中展示。
        /// </summary>
        public static TokenVisualization Build(string text, IReadOnlyList<TokenViewItem> tokens)
        {
            ArgumentNullException.ThrowIfNull(text);
            ArgumentNullException.ThrowIfNull(tokens);

            if (tokens.Count == 0)
                return new TokenVisualization([], false);

            if (text.Length == 0)
                return new TokenVisualization([], true);

            var owners = new int[text.Length];
            Array.Fill(owners, -1);
            var hasZeroWidth = false;

            for (var tokenPos = 0; tokenPos < tokens.Count; tokenPos++)
            {
                var token = tokens[tokenPos];
                var start = Math.Clamp(token.Start, 0, text.Length);
                var end = Math.Clamp(token.End, 0, text.Length);
                if (end <= start)
                {
                    hasZeroWidth = true;
                    continue;
                }

                for (var i = start; i < end; i++)
                {
                    if (owners[i] == -1)
                        owners[i] = tokenPos;
                }
            }

            var segments = new List<TokenTextSegment>();
            var pos = 0;
            while (pos < text.Length)
            {
                var owner = owners[pos];
                var next = pos + 1;
                while (next < text.Length && owners[next] == owner)
                    next++;

                segments.Add(new TokenTextSegment(
                    text[pos..next],
                    owner < 0 ? null : owner,
                    owner >= 0 && tokens[owner].IsSpecial));
                pos = next;
            }

            return new TokenVisualization(segments, hasZeroWidth);
        }
    }

    /// <summary>
    /// 原生 Tokenizer 返回的 Offsets 是 UTF-8 字节偏移，而 .NET 字符串切片需要 UTF-16 字符下标。
    /// 这里一次性建立映射，把可能落在多字节字符内部的区间扩展到完整字符范围。
    /// </summary>
    internal sealed class TokenizerByteOffsetMap
    {
        private readonly int[] _charStartByByte;
        private readonly int[] _charEndByByte;
        private readonly int _byteLength;
        private readonly int _charLength;

        public TokenizerByteOffsetMap(string text)
        {
            ArgumentNullException.ThrowIfNull(text);

            var charStarts = new List<int>();
            var charEnds = new List<int>();
            _charLength = text.Length;

            var i = 0;
            while (i < text.Length)
            {
                var utf16Length = 1;
                if (char.IsHighSurrogate(text[i])
                    && i + 1 < text.Length
                    && char.IsLowSurrogate(text[i + 1]))
                {
                    utf16Length = 2;
                }

                var byteCount = Encoding.UTF8.GetByteCount(text.AsSpan(i, utf16Length));
                for (var b = 0; b < byteCount; b++)
                {
                    charStarts.Add(i);
                    charEnds.Add(i + utf16Length);
                }

                i += utf16Length;
            }

            _charStartByByte = charStarts.ToArray();
            _charEndByByte = charEnds.ToArray();
            _byteLength = _charStartByByte.Length;
        }

        /// <summary>
        /// 将 UTF-8 字节区间 [startByte, endByte) 映射成覆盖它的 UTF-16 字符区间。
        /// 越界偏移收束到文本末尾，零宽/逆序区间映射为同一点。
        /// </summary>
        public (int Start, int End) ToCharRange(ulong startByte, ulong endByte)
        {
            if (_byteLength == 0 || startByte >= (ulong)_byteLength)
                return (_charLength, _charLength);

            var startIndex = (int)startByte;
            var start = _charStartByByte[startIndex];

            if (endByte <= startByte)
                return (start, start);

            if (endByte >= (ulong)_byteLength)
                return (start, _charLength);

            var end = _charEndByByte[(int)endByte - 1];
            return end < start ? (start, start) : (start, end);
        }
    }
}
