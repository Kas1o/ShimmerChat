namespace ShimmerChatLib.Generation
{
    /// <summary>
    /// 某个工具需要随它一起可用的配套工具（例如 Shell 超时确认用的 shell_wait / shell_terminate）。
    /// 配套工具仍通过正常工具创建流程实例化，不是全局注册表。
    /// </summary>
    public interface IToolWithCompanions
    {
        IEnumerable<IToolV2> CreateCompanions(PersistentEnv env);
    }

    public static class ToolCollectionExtensions
    {
        /// <summary>
        /// 加入主工具，并按名称去重地追加它声明的配套工具。
        /// 这样启用 run_cmd 等 Shell 工具时，AI 不会在超时拿到 run_id 后却没有确认/终止工具可用。
        /// </summary>
        public static void AddWithCompanions(this List<IToolV2> tools, IToolV2 tool, PersistentEnv env)
        {
            ArgumentNullException.ThrowIfNull(tools);
            ArgumentNullException.ThrowIfNull(tool);
            ArgumentNullException.ThrowIfNull(env);

            tools.Add(tool);
            if (tool is not IToolWithCompanions companions)
                return;

            var names = tools.Select(t => t.GetDefinition().name).ToHashSet(StringComparer.Ordinal);
            foreach (var companion in companions.CreateCompanions(env))
            {
                var name = companion.GetDefinition().name;
                if (names.Add(name))
                    tools.Add(companion);
            }
        }
    }
}
