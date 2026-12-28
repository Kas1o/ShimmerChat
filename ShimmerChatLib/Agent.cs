using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Runtime.Serialization;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using ShimmerChatLib.Interface;
using ShimmerChatLib.Models;
using ShimmerChatLib.Storage;

namespace ShimmerChatLib
{
    /// <summary>
    /// 关于智能体定义的主对象
    /// </summary>
    public class Agent
    {
        /// <summary>
        /// 智能体GUID
        /// </summary>
		public Guid Guid { get; set; }
        /// <summary>
        /// 智能体名称，用于显示
        /// </summary>
		public string Name { get; set; }
        /// <summary>
        /// 描述，SystemPrompt组织中的主要部分
        /// </summary>
        [Obsolete("ShimmerChat 2.0 中已被私有树替代")]
        public string Description { get; set; }
        /// <summary>
        /// Greeting，新对话时以AI Role发送的第一天Message，可为空
        /// </summary>
		public string? Greeting { get; set; }
        /// <summary>
        /// 其他Greeting，新对话时作为根消息的同级分支添加
        /// </summary>
		public List<string> AlternativeGreetings { get; set; } = new List<string>();
        /// <summary>
        /// 在此智能体进行的对话的Guids
        /// </summary>
		public List<Guid> ChatGuids
        {
            get => field;
            set
            {
                field = value;
            }
        }
        /// <summary>
        /// 头像图像相对于 <see cref="DataPaths.UserUploadImageDirectory"/> 的路径
        /// （例如 <c>avatar.png</c>），null / 空表示无头像。
        /// 解析规则统一走 <see cref="AgentImagePath"/>。
        /// </summary>
        public string? AvatarPath { get; set; }
        /// <summary>
        /// 背景图像相对于 <see cref="DataPaths.UserUploadImageDirectory"/> 的路径
        /// （例如 <c>background.png</c>），null / 空表示无背景图。
        /// </summary>
        public string? BackgroundPath { get; set; }

        /// <summary>
        /// 旧版头像 Guid。仅为读取旧数据保留：反序列化时懒迁移到 <see cref="AvatarPath"/>，
        /// 序列化时不再写出。新代码一律使用 <see cref="AvatarPath"/>。
        /// </summary>
        [Obsolete("使用 AvatarPath；AvatarGuid 仅用于读取旧数据。")]
        [JsonProperty("AvatarGuid")]
        public Guid? AvatarGuid { get; set; }

        /// <summary>
        /// 旧版背景图 Guid。仅用于读取旧数据，迁移语义同 <see cref="AvatarGuid"/>。
        /// </summary>
        [Obsolete("使用 BackgroundPath；BackgroundGuid 仅用于读取旧数据。")]
        [JsonProperty("BackgroundGuid")]
        public Guid? BackgroundGuid { get; set; }

        /// <summary>旧字段不再写回：任意一次保存都会把数据落到新格式。</summary>
        public bool ShouldSerializeAvatarGuid() => false;

        /// <inheritdoc cref="ShouldSerializeAvatarGuid"/>
        public bool ShouldSerializeBackgroundGuid() => false;
        /// <summary>
        /// 预生成树 JSON（生成管线定义）
        /// </summary>
        [Newtonsoft.Json.JsonProperty("ModifierTreeJson")]
        public string? PreGenerationTreeJson { get; set; }

        /// <summary>
        /// 2.0 后生成树 JSON（LLM 响应后处理管线）
        /// </summary>
        public string? PostGenerationTreeJson { get; set; }

        /// <summary>
        /// 2.0 渲染修改树 JSON（Markdown→HTML 渲染管线）
        /// </summary>
        public string? RenderModifierTreeJson { get; set; }

        /// <summary>
        /// 此智能体使用的对话界面配置文件 Id（<see cref="ShimmerChatLib.ChatView.ChatViewProfile.Id"/>）。
        /// null / 空表示使用默认配置文件。
        /// </summary>
        public string? ChatViewProfileId { get; set; }

        /// <summary>
        /// 旧版对话界面 Id。仅为读取旧数据保留，**不参与解析也不迁移**：
        /// Agent 一律通过 <see cref="ChatViewProfileId"/> 选择配置文件，未指定即默认配置文件。
        /// 任意一次保存都会把该字段从存储中移除。
        /// </summary>
        [Obsolete("对话界面已改为配置文件选择，请使用 ChatViewProfileId；旧的 ChatViewId 会被忽略。")]
        [JsonProperty("ChatViewId")]
        public string? ChatViewId { get; set; }

        /// <inheritdoc cref="ChatViewId"/>
        public bool ShouldSerializeChatViewId() => false;

        /// <summary>
        /// 仅用户可见的介绍文本
        /// </summary>
		public string UserIntro { get; set; } = "";
        /// <summary>
        /// Tag，辅助检索用
        /// </summary>
		public List<string> Tags { get; set; } = new List<string>();

		private readonly ILogger<Agent>? _logger;

		const bool EnablePerfLog = false;
		static string PerfNow() => DateTime.Now.ToString("HH:mm:ss.fff");
		void PerfLog(string message)
		{
			if (EnablePerfLog)
			{
				_logger?.LogTrace("[PERF][Agent][{PerfTime}] {Message}", PerfNow(), message);
			}
		}

		#region Export & Import
        /// <summary>
        /// 导出智能体，顺便打包对应的背景图头像
        /// </summary>
        /// <param name="clearChat">清除对话后导出</param>
        /// <returns>导出智能体格式的JSON</returns>
        public string Export(bool clearChat = true)
        {
            var copy = this.MemberwiseClone() as Agent;
            if (clearChat)
                copy!.ChatGuids = [];

            var avatar = ReadImageBase64(this.AvatarPath, "avatar");
            var background = ReadImageBase64(this.BackgroundPath, "background");
            return JsonConvert.SerializeObject(new AgentExportStructure
            (
                Agent : copy!,
                AvatarBase64 : avatar,
                BackgroundBase64 : background
            ), new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include,
            });
        }

        /// <summary>
        /// 导入智能体，顺便导入对应的背景头像（如果包含了）
        /// </summary>
        /// <param name="importJson">输入的JSON</param>
        /// <param name="clearChat">导入时清除对话数据</param>
        /// <returns>Agent 对象</returns>
        public static Agent Import(string importJson, bool clearChat = true)
        {
            var importStructure = JsonConvert.DeserializeObject<AgentExportStructure>(importJson);

            if (importStructure?.Agent == null)
            {
                throw new InvalidOperationException($"Agent Import Failed, Invalid JSON.");
            }
            
            var agent = importStructure.Agent;
            if (clearChat)
            {
                agent.ChatGuids = [];
            }
            if (!string.IsNullOrEmpty(importStructure.AvatarBase64))
            {
                agent.AvatarPath = WriteImportedImage(importStructure.AvatarBase64, "avatar");
            }
            if (!string.IsNullOrEmpty(importStructure.BackgroundBase64))
            {
                agent.BackgroundPath = WriteImportedImage(importStructure.BackgroundBase64, "background");
            }
            return agent;
		}

        /// <summary>
        /// 把导出包里的 Base64 图像写成 UserUploadImage 下的新文件，并返回相对路径。
        /// 扩展名按实际文件头选择（不信任导出包里的路径）；无法识别的数据显式失败。
        /// </summary>
        private static string WriteImportedImage(string base64, string imageKind)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"Imported {imageKind} is not valid Base64 data.", ex);
            }

            var mimeType = ImageMimeDetector.Detect(bytes)
                ?? throw new InvalidDataException(
                    $"Imported {imageKind} is not a supported image " +
                    $"(expected: {string.Join(", ", ImageAttachmentRules.SupportedMimeTypes)}).");

            var fileName = AgentImagePath.NewFileName(ImageAttachmentRules.MimeToExtension[mimeType]);
            var fullPath = AgentImagePath.GetFullPath(fileName);

            Directory.CreateDirectory(AgentImagePath.RootDirectory);
            File.WriteAllBytes(fullPath, bytes);
            return fileName;
        }

        /// <summary>
        /// 读取 Agent 图像为 Base64。路径非法（试图越出上传目录）时显式失败；
        /// 文件缺失时返回 null，保持旧版「图像不在就只导出定义」的行为。
        /// </summary>
        private static string? ReadImageBase64(string? relativePath, string imageKind)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return null;

            if (!AgentImagePath.TryGetFullPath(relativePath, out var fullPath) || fullPath == null)
            {
                throw new InvalidOperationException(
                    $"Agent {imageKind} path '{relativePath}' is invalid: it must be a relative path inside " +
                    $"'{AgentImagePath.RootDirectory}'.");
            }

            if (!File.Exists(fullPath))
                return null;

            return Convert.ToBase64String(File.ReadAllBytes(fullPath));
        }
		#endregion
		#region Save & Load
        /// <summary>
        /// 保存Agent定义（不包括每个对话的数据）
        /// </summary>
        /// <param name="kvDataService"></param>
		public void Save(IKVDataService kvDataService)
        {
            var agentJson = JsonConvert.SerializeObject(this);
            kvDataService.Write("Agents", Guid.ToString(), agentJson);
        }

        /// <summary>
        /// 加载Agent 定义
        /// </summary>
        /// <param name="guid">需要加载的Agent 的 GUID </param>
        /// <param name="kvDataService"></param>
        /// <returns>Agent对象</returns>
        /// <exception cref="InvalidOperationException"></exception>
        public static Agent Load(Guid guid, IKVDataService kvDataService)
        {
            var agentJson = kvDataService.Read("Agents", guid.ToString());
            if (agentJson == null)
            {
                throw new InvalidOperationException($"Agent with GUID '{guid}' not found.");
            }
            return JsonConvert.DeserializeObject<Agent>(agentJson) ?? throw new InvalidOperationException($"Agent with GUID '{guid}' not found.");
        }

        private static readonly object UpdateLock = new();

        /// <summary>
        /// 以进程内互斥的方式读取最新 Agent、应用指定字段变更并写回。
        /// Blazor Server 多电路（多连接）下，聊天链路与编辑器各自持有独立的
        /// Agent 副本；若直接整对象 Save，会产生“最后写入覆盖”并丢失另一侧的编辑。
        /// 所有“只改部分字段”的更新都应经由此方法，避免相互覆盖。
        /// </summary>
        public static Agent Update(Guid guid, IKVDataService kvDataService, Action<Agent> mutate)
        {
            lock (UpdateLock)
            {
                var agent = Load(guid, kvDataService);
                mutate(agent);
                agent.Save(kvDataService);
                return agent;
            }
        }
		#endregion
		#region Statics
        /// <summary>
        /// 获得所有的Agent的 GUIDs （适用于获取所有Agent时）
        /// </summary>
        /// <param name="kvDataService"></param>
        /// <returns>所有Agent 的 GUIDs 的列表</returns>
        /// <exception cref="IOException"/>
		public static List<Guid> GetAllAgentGuids(IKVDataService kvDataService)
        {
            var agentsJson = kvDataService.Read("Agents", "__AllAgents__");
            if (agentsJson == null)
            {
                return new List<Guid>();
            }
            return JsonConvert.DeserializeObject<List<Guid>>(agentsJson) ?? throw new IOException("无法正常加载所有Agent的GUIDs的数据");
        }

        /// <summary>
        /// 保存所有Agent的GUIDs列表 （新增、删除Agent时）
        /// </summary>
        /// <param name="kvDataService"></param>
        /// <param name="agentGuids"></param>
        private static void SaveAllAgentGuids(IKVDataService kvDataService, List<Guid> agentGuids)
        {
            var agentsJson = JsonConvert.SerializeObject(agentGuids);
            kvDataService.Write("Agents", "__AllAgents__", agentsJson);
        }

        /// <summary>
        /// 添加一个新的Agent GUID 到所有Agent GUIDs 的列表。（典型场景：新建Agent）
        /// </summary>
        /// <param name="agent"></param>
        /// <param name="kvDataService"></param>
        public static void AddAgentToAll(Agent agent, IKVDataService kvDataService)
        {
            var agentGuids = GetAllAgentGuids(kvDataService);
            if (!agentGuids.Contains(agent.Guid))
            {
                agentGuids.Add(agent.Guid);
                SaveAllAgentGuids(kvDataService, agentGuids);
            }
        }

        /// <summary>
        /// 从所有Agent GUIDs 的列表中删除一个Agent GUID （典型场景：删除Agent）
        /// </summary>
        /// <param name="agent"></param>
        /// <param name="kvDataService"></param>
        public static void RemoveAgentFromAll(Agent agent, IKVDataService kvDataService)
        {
            var agentGuids = GetAllAgentGuids(kvDataService);
            if (agentGuids.Contains(agent.Guid))
            {
                agentGuids.Remove(agent.Guid);
                SaveAllAgentGuids(kvDataService, agentGuids);
            }
        }
		#endregion
		#region ChatUtil
        /// <summary>
        /// 向此智能体添加一个对话，新对话插入到列表开头（最新的在前）
        /// </summary>
        /// <param name="chatGuid">要添加的对话 GUID</param>
        public void AddChatGuid(Guid chatGuid)
        {
            if (!ChatGuids.Contains(chatGuid))
            {
                ChatGuids.Insert(0, chatGuid);
            }
        }

        /// <summary>
        /// 从此智能体中移除一个对话
        /// </summary>
        /// <param name="chatGuid">要移除的对话 GUID</param>
        public void RemoveChatGuid(Guid chatGuid)
        {
            ChatGuids.Remove(chatGuid);
        }

        /// <summary>
        /// 将指定聊天移动到列表开头（表示最新更新）
        /// </summary>
        public void MoveChatToTop(Guid chatGuid)
        {
            if (ChatGuids.Contains(chatGuid))
            {
                ChatGuids.Remove(chatGuid);
                ChatGuids.Insert(0, chatGuid);
            }
        }

        /// <summary>
        /// 获取此智能体下的所有对话
        /// </summary>
        /// <param name="kvDataService">持久化数据服务</param>
        /// <returns>对话列表</returns>
        public List<Chat> GetChats(IKVDataService kvDataService)
        {
            var chats = new List<Chat>();
            foreach (var chatGuid in ChatGuids)
            {
                try
                {
                    var chat = Chat.Load(chatGuid, kvDataService);
                    chats.Add(chat);
                }
                catch (Exception ex)
                {
                    // Handle exception if chat fails to load
                    _logger?.LogWarning("Failed to load chat with GUID '{ChatGuid}': {Message}", chatGuid, ex.Message);
                }
            }
            return chats;
        }

        /// <summary>
        /// 获取指定范围的聊天列表
        /// chatGuids 已经按 LastModifyTime 降序排列，直接按索引范围返回
        /// </summary>
        public List<Chat> GetChatsRange(IKVDataService kvDataService, int startIndex, int count)
        {
            var rangeGuids = ChatGuids
                .Skip(startIndex)
                .Take(count)
                .ToList();

            var chats = new List<Chat>();
            foreach (var chatGuid in rangeGuids)
            {
                try
                {
                    var chat = Chat.Load(chatGuid, kvDataService);
                    chats.Add(chat);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("Failed to load chat with GUID '{ChatGuid}': {Message}", chatGuid, ex.Message);
                }
            }

            return chats;
        }

        /// <summary>
        /// 获取指定范围的对话摘要列表
        /// chatGuids 已经按 LastModifyTime 降序排列，直接按索引范围返回
        /// </summary>
        /// <param name="kvDataService">持久化数据服务</param>
        /// <param name="startIndex">起始索引</param>
        /// <param name="count">要获取的数量</param>
        /// <returns>对话摘要列表</returns>
        public List<ChatSummary> GetChatSummariesRange(IKVDataService kvDataService, int startIndex, int count)
        {
            var swTotal = Stopwatch.StartNew();
            var rangeGuids = ChatGuids
                .Skip(startIndex)
                .Take(count)
                .ToList();

            var summaries = new List<ChatSummary>();
            int successCount = 0;
            int failedCount = 0;
            long totalLoadTicks = 0;

            foreach (var chatGuid in rangeGuids)
            {
                try
                {
                    var swLoad = Stopwatch.StartNew();
                    var chat = Chat.Load(chatGuid, kvDataService);
                    swLoad.Stop();
                    totalLoadTicks += swLoad.ElapsedTicks;

                    summaries.Add(new ChatSummary
                    {
                        Guid = chat.Guid,
                        Name = chat.Name,
                        CreateTime = chat.CreateTime,
                        LastModifyTime = chat.LastModifyTime,
                        LastMessagePreview = chat.LastMessagePreview,
                        MessageCount = chat.MessageCount,
                        ProviderSource = chat.ProviderSource
                    });
                    successCount++;
                }
                catch (Exception ex)
                {
                    failedCount++;
                    _logger?.LogWarning("Failed to load chat summary for GUID '{ChatGuid}': {Message}", chatGuid, ex.Message);
                }
            }

            swTotal.Stop();
            var avgLoadMs = successCount > 0
                ? TimeSpan.FromTicks(totalLoadTicks).TotalMilliseconds / successCount
                : 0;
            PerfLog($"GetChatSummariesRange done: agentGuid={Guid}, start={startIndex}, count={count}, requested={rangeGuids.Count}, success={successCount}, failed={failedCount}, avgChatLoadMs={avgLoadMs:F3}, elapsedMs={swTotal.ElapsedMilliseconds}");

            return summaries;
        }

        /// <summary>
        /// 获取单个对话的摘要信息
        /// </summary>
        /// <param name="chatGuid">对话 GUID</param>
        /// <param name="kvDataService">持久化数据服务</param>
        /// <returns>对话摘要对象</returns>
        public ChatSummary GetChatSummary(Guid chatGuid, IKVDataService kvDataService)
        {
            var chat = Chat.Load(chatGuid, kvDataService);
            return new ChatSummary
            {
                Guid = chat.Guid,
                Name = chat.Name,
                CreateTime = chat.CreateTime,
                LastModifyTime = chat.LastModifyTime,
                LastMessagePreview = chat.LastMessagePreview,
                MessageCount = chat.MessageCount,
                ProviderSource = chat.ProviderSource
            };
        }

        /// <summary>
        /// 获取聊天总数
        /// </summary>
        public int GetChatCount()
        {
            return ChatGuids.Count;
        }

        /// <summary>
        /// 获取指定 GUID 的对话对象
        /// </summary>
        /// <param name="chatGuid">对话 GUID</param>
        /// <param name="kvDataService">持久化数据服务</param>
        /// <returns>对话对象</returns>
        /// <exception cref="InvalidOperationException">当对话 GUID 不存在于此智能体中时抛出</exception>
        public Chat GetChat(Guid chatGuid, IKVDataService kvDataService)
        {
            if (!ChatGuids.Contains(chatGuid))
            {
                throw new InvalidOperationException($"Chat with GUID '{chatGuid}' not found in agent.");
            }
            return Chat.Load(chatGuid, kvDataService);
        }
		#endregion
        /// <summary>
        /// 留由 Newtonsoft.Json 使用。
        /// </summary>
        #pragma warning disable CS8618
        private Agent()
        {

        }

        private Agent(ILogger<Agent> logger)
        {
            _logger = logger;
        }
        #pragma warning restore CS8618

        /// <summary>
        /// 旧数据懒迁移：旧版只存 <see cref="AvatarGuid"/> / <see cref="BackgroundGuid"/>，
        /// 对应文件固定为 <c>{guid}.png</c>。反序列化后立即换算成路径，读取方无需再关心 Guid；
        /// 启动时的 <c>AgentMigrationService</c> 会再保存一次，清掉旧字段。
        /// </summary>
        [OnDeserialized]
        private void MigrateLegacyImageReferences(StreamingContext context)
        {
#pragma warning disable CS0618 // 兼容旧数据
            if (string.IsNullOrWhiteSpace(AvatarPath) && AvatarGuid is Guid avatarGuid)
                AvatarPath = $"{avatarGuid}.png";

            if (string.IsNullOrWhiteSpace(BackgroundPath) && BackgroundGuid is Guid backgroundGuid)
                BackgroundPath = $"{backgroundGuid}.png";
#pragma warning restore CS0618
        }

        /// <summary>
        /// 创建一个新的智能体实例
        /// </summary>
        /// <param name="name">智能体名称</param>
        /// <param name="introduce">描述</param>
        /// <param name="greeting">欢迎语，可为空</param>
        /// <param name="alternativeGreetings">备选欢迎语列表，可为空</param>
        /// <returns>新创建的 Agent 实例</returns>
        public static Agent Create(string name, string introduce, string? greeting = null, List<string>? alternativeGreetings = null)
		{
			return new Agent
			{
				ChatGuids = new List<Guid>(),
				Name = name,
				UserIntro = introduce,
				Guid= Guid.NewGuid(),
				Greeting = greeting,
				AlternativeGreetings = alternativeGreetings ?? new List<string>(),
				Tags = new List<string>()
			};
		}
		#region Equal
        /// <summary>
        /// 基于 GUID 比较两个 Agent 是否相等
        /// </summary>
        /// <param name="obj">要比较的对象</param>
        /// <returns>若 GUID 相同则为 true</returns>
        public override bool Equals(object? obj)
		{
			if(obj is Agent agent)
			{
				return agent.Guid == this.Guid;
			}
			return false;
		}

        /// <summary>
        /// 返回基于 GUID 的哈希码
        /// </summary>
        /// <returns>GUID 的哈希码</returns>
        public override int GetHashCode()
		{
			return Guid.GetHashCode();
		}
		#endregion
	}

    /// <summary>
    /// 导出的 Agent 结构。
    /// 因为 Agent 保存的是图像相对路径，导出时需要包含图像的 Base64 编码，
    /// 导入端再按文件头选择扩展名落盘并写回新的相对路径。
    /// </summary>
    public record AgentExportStructure
    (
        Agent? Agent,
        string? AvatarBase64,
        string? BackgroundBase64
    );
}
