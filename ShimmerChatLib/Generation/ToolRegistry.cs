using System.Reflection;
using Microsoft.Extensions.Logging;
using ShimmerChatLib.Interface;

namespace ShimmerChatLib.Generation
{
    public record ToolMetadata(string NameKey, string DescriptionKey, string[] CategoryKeys, Type Type)
    {
        public string TypeName => Type.FullName!;
    }

    /// <summary>
    /// IAutoCreateToolV2 实现的集中式缓存。扫描委托给 <see cref="IPluginLoaderService"/>。
    /// </summary>
    public class ToolRegistry : IToolRegistry
    {
        private readonly Lazy<IReadOnlyList<ToolMetadata>> _tools;
        private readonly ILogger<ToolRegistry> _logger;

        public ToolRegistry(IPluginLoaderService pluginLoader, ILogger<ToolRegistry> logger)
        {
            _logger = logger;
            _tools = new Lazy<IReadOnlyList<ToolMetadata>>(() => ScanAll(pluginLoader, _logger));
        }

        public IReadOnlyList<ToolMetadata> AllTools => _tools.Value;

        public ToolMetadata? FindByName(string name) =>
            _tools.Value.FirstOrDefault(t => t.NameKey == name);

        public ToolMetadata? FindByTypeName(string typeName) =>
            _tools.Value.FirstOrDefault(t => t.TypeName == typeName);

        public IAutoCreateToolV2? CreateInstance(string typeName, PersistentEnv env)
            => TryCreateInstance(typeName, env).Tool;

        public IAutoCreateToolV2? CreateInstance(Type type, PersistentEnv env)
            => TryCreateInstance(type, env).Tool;

        public ToolCreateResult TryCreateInstance(string typeName, PersistentEnv env)
        {
            var meta = FindByTypeName(typeName);
            return meta == null
                ? ToolCreateResult.TypeNotFound(typeName)
                : TryCreateInstance(meta.Type, env);
        }

        public ToolCreateResult TryCreateInstance(Type type, PersistentEnv env)
        {
            ArgumentNullException.ThrowIfNull(type);
            ArgumentNullException.ThrowIfNull(env);

            if (!typeof(IAutoCreateToolV2).IsAssignableFrom(type))
                return ToolCreateResult.NotAutoCreate(type);

            // 精确匹配 static Create(PersistentEnv)，避免 AmbiguousMatch 或错误重载。
            var createMethod = type.GetMethod(
                "Create",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: [typeof(PersistentEnv)],
                modifiers: null);

            if (createMethod == null || !typeof(IAutoCreateToolV2).IsAssignableFrom(createMethod.ReturnType))
                return ToolCreateResult.CreateFailed(new InvalidOperationException(
                    $"'{type.FullName}.Create(PersistentEnv)' is missing or has a wrong return type."));

            try
            {
                var created = createMethod.Invoke(null, [env]);
                if (created is not IAutoCreateToolV2 tool)
                    return ToolCreateResult.CreateFailed(new InvalidOperationException(
                        $"'{type.FullName}.Create(PersistentEnv)' returned null or a non-IAutoCreateToolV2 value."));

                return ToolCreateResult.Ok(tool);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is CapabilityUnavailableException capability)
            {
                return ToolCreateResult.CapabilityMissing(capability);
            }
            catch (TargetInvocationException ex)
            {
                return ToolCreateResult.CreateFailed(ex.InnerException ?? ex);
            }
            catch (CapabilityUnavailableException capability)
            {
                return ToolCreateResult.CapabilityMissing(capability);
            }
            catch (Exception ex)
            {
                // 反射调用还可能抛 MethodAccess/参数绑定等异常；统一转成结构化失败，
                // 由节点决定是跳过还是终止，不能把异常漏给管线。
                return ToolCreateResult.CreateFailed(ex);
            }
        }

        private static List<ToolMetadata> ScanAll(IPluginLoaderService pluginLoader, ILogger<ToolRegistry> logger)
        {
            var types = pluginLoader.GetImplementingTypes(typeof(IAutoCreateToolV2));
            var result = new List<ToolMetadata>(types.Count);

            var flags = BindingFlags.Public | BindingFlags.Static;
            foreach (var type in types)
            {
                try
                {
                    var nameProp = type.GetProperty("NameKey", flags);
                    if (nameProp == null) continue;
                    var name = (string)nameProp.GetValue(null)!;

                    var descProp = type.GetProperty("DescriptionKey", flags);
                    var desc = descProp != null ? (string)descProp.GetValue(null)! : "";

                    var catProp = type.GetProperty("CategoryKeys", flags);
                    var cat = catProp != null ? (string[])catProp.GetValue(null)! : [];

                    result.Add(new ToolMetadata(name, desc, cat, type));
                }
                catch(Exception ex)
                {
                    logger.LogError(ex, "AutoCreateTool Error({TypeName}): {Ex}", type.FullName, ex);
                }
            }
            return result;
        }
    }
}
