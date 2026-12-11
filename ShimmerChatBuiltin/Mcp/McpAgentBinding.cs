using Newtonsoft.Json;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Mcp
{
    /// <summary>
    /// Agent 级 MCP 加载清单：该 Agent <b>要求加载</b>的端点。
    /// <para>
    /// 只保存端点的稳定引用键 <see cref="McpEndpointConfig.Key"/>（不是可编辑的
    /// <see cref="McpEndpointConfig.Id"/>），因此修改端点显示名不会让清单失效；
    /// 清单顺序就是聊天侧栏中的显示顺序。
    /// </para>
    /// <para>
    /// 与全局端点目录分开存放：端点目录是「有哪些服务器」，
    /// 本清单是「这个 Agent 要用哪些」。聊天侧栏据此过滤，
    /// 因此没有被任何 Agent 要求的端点不会出现在侧栏。
    /// </para>
    /// </summary>
    public class McpAgentBinding
    {
        /// <summary>要求加载的端点引用键；顺序即侧栏顺序。</summary>
        public List<string> Endpoints { get; set; } = [];

        /// <summary>该清单是否已要求加载指定端点（大小写不敏感）。</summary>
        public bool Contains(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            return Endpoints.Any(existing => string.Equals(existing, key.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 追加一个端点引用键。已存在或键为空时返回 false，由调用方决定如何提示
        /// （不在这里静默吞掉一次用户操作）。
        /// </summary>
        public bool Add(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (Contains(key)) return false;

            Endpoints.Add(key.Trim());
            return true;
        }

        /// <summary>移除一个端点引用键；原本不存在时返回 false。</summary>
        public bool Remove(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;

            var removed = false;
            for (var i = Endpoints.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(Endpoints[i], key.Trim(), StringComparison.OrdinalIgnoreCase)) continue;

                Endpoints.RemoveAt(i);
                removed = true;
            }

            return removed;
        }

        /// <summary>
        /// 归一化从存储读取的清单：去空白、去空项、按首次出现去重（保留顺序）。
        /// 这是数据卫生而非错误掩蔽——悬空引用仍由
        /// <see cref="McpAgentBindingStore.Resolve"/> 显式报告给调用方。
        /// </summary>
        internal void Normalize()
        {
            Endpoints ??= [];

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalized = new List<string>(Endpoints.Count);
            foreach (var key in Endpoints)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;

                var trimmed = key.Trim();
                if (seen.Add(trimmed)) normalized.Add(trimmed);
            }

            Endpoints = normalized;
        }
    }

    /// <summary>
    /// 清单解析结果。可加载端点与悬空引用分开返回，调用方必须把
    /// <see cref="MissingKeys"/> 呈现给用户，不能只拿 <see cref="Loadable"/> 就当「一切正常」。
    /// </summary>
    public sealed record McpAgentBindingResolution(
        IReadOnlyList<McpEndpointConfig> Loadable,
        IReadOnlyList<string> MissingKeys);

    /// <summary>
    /// Agent 级 MCP 加载清单的持久化与解析。
    /// <para>
    /// 存放在 KVData 空间 <c>Mcp</c>、键 <c>agent_{AgentGuid:N}</c>。
    /// 与 <see cref="McpEndpointCatalog"/> 一样，读取失败（JSON 损坏 / 根节点为 null）
    /// 抛 <see cref="McpConfigException"/>，由面板或节点显式呈现，绝不静默当成空清单。
    /// </para>
    /// </summary>
    public static class McpAgentBindingStore
    {
        /// <summary>与端点目录共用同一个 KV 空间，MCP 的持久化数据集中在一处。</summary>
        public const string SpaceId = "Mcp";

        /// <summary>
        /// 清单存储键。避免使用冒号等文件系统非法字符
        /// （文件存储实现会把它们替换掉，导致读写键不一致）。
        /// </summary>
        public static string KeyFor(Guid agentGuid) => $"agent_{agentGuid:N}";

        /// <summary>
        /// 读取指定 Agent 的加载清单。从未配置过时返回空清单；
        /// 数据损坏时抛 <see cref="McpConfigException"/>。
        /// </summary>
        public static McpAgentBinding Load(IKVDataService kvData, Guid agentGuid)
        {
            var key = KeyFor(agentGuid);
            var json = kvData.Read(SpaceId, key);
            if (string.IsNullOrWhiteSpace(json)) return new McpAgentBinding();

            try
            {
                var binding = JsonConvert.DeserializeObject<McpAgentBinding>(json)
                    ?? throw new McpConfigException(
                        $"MCP agent binding deserialized to null (space '{SpaceId}', key '{key}').");

                binding.Normalize();
                return binding;
            }
            catch (JsonException ex)
            {
                throw new McpConfigException(
                    $"MCP agent binding is not valid JSON (space '{SpaceId}', key '{key}'): {ex.Message}", ex);
            }
        }

        /// <summary>写入指定 Agent 的加载清单。空清单同样落盘，以区分「已清空」与「从未配置」。</summary>
        public static void Save(IKVDataService kvData, Guid agentGuid, McpAgentBinding binding)
        {
            ArgumentNullException.ThrowIfNull(binding);

            if (agentGuid == Guid.Empty)
                throw new ArgumentException("Cannot save an MCP agent binding for an empty agent Guid.", nameof(agentGuid));

            binding.Normalize();
            kvData.Write(
                SpaceId,
                KeyFor(agentGuid),
                JsonConvert.SerializeObject(binding, Formatting.Indented));
        }

        /// <summary>
        /// 把清单解析为可加载的端点，同时报告悬空引用（端点已删除）。
        /// 结果按清单顺序排列；清单中重复的键只解析一次。
        /// </summary>
        public static McpAgentBindingResolution Resolve(
            McpAgentBinding binding, IReadOnlyList<McpEndpointConfig> catalog)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentNullException.ThrowIfNull(catalog);

            var loadable = new List<McpEndpointConfig>(binding.Endpoints.Count);
            var missing = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var key in binding.Endpoints)
            {
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key.Trim()))
                    continue;

                var endpoint = McpEndpointCatalog.Find(catalog, key);
                if (endpoint == null)
                    missing.Add(key);
                else
                    loadable.Add(endpoint);
            }

            return new McpAgentBindingResolution(loadable, missing);
        }
    }
}
