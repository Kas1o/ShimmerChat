namespace ShimmerChatBuiltin.API;

/// <summary>
/// 模型候选列表的过滤与键盘高亮计算。
/// 抽成纯函数是为了让 <see cref="ModelSelector"/> 的列表行为可测试，
/// 组件本身不再保留第二套过滤/边界规则。
/// </summary>
internal static class ModelOptionList
{
    /// <summary>
    /// 按输入文本做大小写不敏感的包含匹配；空查询返回全部候选。
    /// 返回顺序与 <paramref name="options"/> 一致，不做排序或去重。
    /// </summary>
    public static IReadOnlyList<string> Filter(IReadOnlyList<string> options, string? query)
    {
        var text = (query ?? string.Empty).Trim();
        if (text.Length == 0)
            return options;

        var matches = new List<string>();
        foreach (var option in options)
        {
            if (option.Contains(text, StringComparison.OrdinalIgnoreCase))
                matches.Add(option);
        }

        return matches;
    }

    /// <summary>
    /// 移动键盘高亮位置。没有高亮（-1）时从对应方向的一端进入；
    /// 越界时停在端点而非回绕，避免长列表里连按方向键绕回开头。
    /// </summary>
    public static int MoveActive(int current, int delta, int count)
    {
        if (count <= 0)
            return -1;

        if (current < 0)
            return delta >= 0 ? 0 : count - 1;

        var next = current + delta;
        if (next < 0)
            return 0;
        if (next >= count)
            return count - 1;

        return next;
    }
}
