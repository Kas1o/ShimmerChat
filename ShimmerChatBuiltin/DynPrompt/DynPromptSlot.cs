using ShimmerChatLib.Generation;
using ShimmerChatBuiltin.Templating;

namespace ShimmerChatBuiltin.DynPrompt
{
    /// <summary>
    /// DynPrompt 注入槽的共享契约：元数据标记、模板、识别与写入只在这里定义，
    /// 注入槽节点与 DynPrompt 节点读同一份定义，避免标记字符串出现平行副本。
    /// </summary>
    public static class DynPromptSlot
    {
        /// <summary>注入槽片段的元数据标记键。带此键的片段即注入位置。</summary>
        public const string MetadataKey = "dynprompt_slot";

        /// <summary>槽位模板保存在元数据中，后续 DynPromptNode 不直接持有槽位节点实例。</summary>
        public const string TemplateMetadataKey = "dynprompt_slot_template";

        /// <summary>默认模板保持旧行为：直接输出按换行累积的词条正文。</summary>
        public const string DefaultTemplate = "{{ content }}";

        internal const string RawContentMetadataKey = "dynprompt_slot_raw_content";
        internal const string ItemsMetadataKey = "dynprompt_slot_items";

        internal sealed record Entry(string Name, string Content);

        public static bool IsSlot(ContextSegment segment) =>
            segment.Metadata.ContainsKey(MetadataKey);

        /// <summary>写入槽位模板；空模板按空字符串处理，不在这里提前渲染（没有插入时槽位仍为空）。</summary>
        public static void Initialize(ContextSegment slot, string? template)
        {
            slot.Metadata[MetadataKey] = true;
            slot.Metadata[TemplateMetadataKey] = template ?? string.Empty;
        }

        /// <summary>
        /// 追加一条词条并按槽位模板重新生成整个槽位内容。原始累积文本与词条列表保存在元数据里，
        /// 模板每次从数据重算，而不是在上一次渲染结果后面继续拼接。渲染失败时不改动槽位。
        /// </summary>
        internal static ScribanRenderResult AppendContent(
            ContextSegment slot,
            string termName,
            string termContent,
            PreNodeExecutionContext executionContext)
        {
            var content = termContent ?? string.Empty;
            var template = slot.Metadata.TryGetValue(TemplateMetadataKey, out var templateValue)
                && templateValue is string configuredTemplate
                    ? configuredTemplate
                    : DefaultTemplate;

            var rawContent = slot.Metadata.TryGetValue(RawContentMetadataKey, out var rawValue)
                && rawValue is string storedRaw
                    ? storedRaw
                    : slot.Message.Content ?? string.Empty;
            var nextRawContent = string.IsNullOrEmpty(rawContent)
                ? content
                : rawContent + "\n" + content;

            var items = slot.Metadata.TryGetValue(ItemsMetadataKey, out var itemsValue)
                && itemsValue is List<Entry> existing
                    ? existing
                    : [];
            var nextItems = new List<Entry>(items.Count + 1);
            nextItems.AddRange(items);
            nextItems.Add(new Entry(termName, content));

            var scriptItems = ScribanPromptRenderer.CreateArray(nextItems.Select(item =>
                (object?)ScribanPromptRenderer.CreateObject(
                    ("name", item.Name),
                    ("content", item.Content))));
            var nodeModel = ScribanPromptRenderer.CreateModel(
                ("content", nextRawContent),
                ("items", scriptItems),
                ("count", nextItems.Count),
                ("added_name", termName),
                ("added_content", content));
            var model = ScribanExecutionContext.CreatePreModel(executionContext, nodeModel);
            var rendered = ScribanPromptRenderer.Render(template, model);
            if (!rendered.Success)
                return rendered;

            slot.Metadata[RawContentMetadataKey] = nextRawContent;
            slot.Metadata[ItemsMetadataKey] = nextItems;
            slot.Message.Content = rendered.Text ?? string.Empty;
            return rendered;
        }
    }
}
