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
}
