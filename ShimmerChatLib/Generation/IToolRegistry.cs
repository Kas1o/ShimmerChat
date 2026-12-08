namespace ShimmerChatLib.Generation
{
    public interface IToolRegistry
    {
        IReadOnlyList<ToolMetadata> AllTools { get; }
        ToolMetadata? FindByName(string name);
        ToolMetadata? FindByTypeName(string typeName);
        IAutoCreateToolV2? CreateInstance(string typeName, PersistentEnv env);
        IAutoCreateToolV2? CreateInstance(Type type, PersistentEnv env);

        /// <summary>
        /// 结构化构造：区分类型不存在/未实现自动创建/能力缺失/构造异常。
        /// 默认实现退化为旧的 null 语义，供旧实现/测试桩兼容；ToolRegistry 覆盖为完整分类。
        /// </summary>
        ToolCreateResult TryCreateInstance(string typeName, PersistentEnv env)
        {
            var tool = CreateInstance(typeName, env);
            return tool != null
                ? ToolCreateResult.Ok(tool)
                : ToolCreateResult.TypeNotFound(typeName);
        }

        /// <summary>结构化构造（按类型）。默认实现退化为旧的 null 语义。</summary>
        ToolCreateResult TryCreateInstance(Type type, PersistentEnv env)
        {
            var tool = CreateInstance(type, env);
            return tool != null
                ? ToolCreateResult.Ok(tool)
                : ToolCreateResult.TypeNotFound(type.FullName ?? type.Name);
        }
    }
}
