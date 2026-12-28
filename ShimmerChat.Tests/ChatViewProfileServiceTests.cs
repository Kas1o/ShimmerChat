using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using ShimmerChat.Singletons;
using ShimmerChatBuiltin.ChatView.Standard;
using ShimmerChatLib;
using ShimmerChatLib.ChatView;
using ShimmerChatLib.Interface;

namespace ShimmerChat.Tests;

/// <summary>
/// 对话界面配置文件服务的行为契约：默认配置文件懒创建、旧选择不迁移、
/// 配置文件解析出强类型配置，以及缺失 / 非法数据时的显式回退（不静默修补）。
/// </summary>
public class ChatViewProfileServiceTests
{
    private static readonly ChatViewInfo StandardView = new(
        "standard",
        "chatview.standard",
        "chatview.standard.desc",
        "💬",
        0,
        true,
        typeof(StandardChatView),
        typeof(StandardChatViewConfig),
        typeof(StandardChatViewConfigEditor));

    private static ChatViewProfileService CreateService(MemoryKV kv, IChatViewRegistry? registry = null)
    {
        var loc = new Mock<ILocService>();
        loc.SetupGet(l => l.CurrentCulture).Returns("zh-CN");
        loc.Setup(l => l[It.IsAny<string>()]).Returns<string>(key => key);
        loc.Setup(l => l.Format(It.IsAny<string>(), It.IsAny<object[]>()))
            .Returns<string, object[]>((key, args) => $"{key}|{string.Join(",", args)}");
        loc.Setup(l => l.Format(It.IsAny<string>(), It.IsAny<(string, object)[]>()))
            .Returns<string, (string, object)[]>((key, args) => key);

        return new ChatViewProfileService(
            kv,
            registry ?? new StubRegistry(StandardView),
            loc.Object,
            NullLogger<ChatViewProfileService>.Instance);
    }

    private static StandardChatViewConfig ParseConfig(ChatViewProfile profile)
    {
        ChatViewConfigCodec.TryDeserialize(StandardView, profile.ConfigJson, out var config, out var error)
            .Should().BeTrue(error);
        return config.Should().BeOfType<StandardChatViewConfig>().Which;
    }

    [Fact]
    public void GetAll_LazilyCreatesDefaultProfile_WithStandardViewDefaults()
    {
        var kv = new MemoryKV();
        var service = CreateService(kv);

        var all = service.GetAll();

        all.Should().ContainSingle();
        var def = all[0];
        def.Id.Should().Be(ChatViewProfile.DefaultId);
        def.BaseViewId.Should().Be("standard");
        def.Name.Should().Be("chatview.profile.default_name");
        var config = ParseConfig(def);
        config.ToolCallDisplayMode.Should().Be(StandardToolCallDisplayMode.Normal);
        config.ThinkingExpandedByDefault.Should().BeFalse();
        config.ToolCallExpandedByDefault.Should().BeFalse();
        config.ToolResultExpandedByDefault.Should().BeFalse();
        config.AiBubbleEnabled.Should().BeFalse();
        config.ShowUserName.Should().BeFalse();
        config.ShowAgentName.Should().BeTrue();
        kv.Read(ChatViewProfileStore.SpaceId, ChatViewProfileStore.StoreKey).Should().NotBeNull();
    }

    [Fact]
    public void DefaultProfile_SeedsLegacyMiscDisplayFlagsOnlyWhenCreated()
    {
        var kv = new MemoryKV();
        kv.Write("App", "thinking_collapsed", "false");
        kv.Write("App", "toolcall_collapsed", "false");
        kv.Write("App", "toolresult_collapsed", "true");

        var first = CreateService(kv).GetAll().Single();
        var seeded = ParseConfig(first);
        seeded.ThinkingExpandedByDefault.Should().BeTrue();
        seeded.ToolCallExpandedByDefault.Should().BeTrue();
        seeded.ToolResultExpandedByDefault.Should().BeFalse();

        // 默认配置文件创建后完全由配置承载；之后的旧 KV 改动不应再影响它。
        kv.Write("App", "thinking_collapsed", "true");
        var reloaded = ParseConfig(CreateService(kv).GetAll().Single());
        reloaded.ThinkingExpandedByDefault.Should().BeTrue();
    }

    [Fact]
    public void ResolveForAgent_UsesDefaultProfile_AndDoesNotMigrateLegacyChatViewId()
    {
        var kv = new MemoryKV();
        var service = CreateService(kv);
        var agent = Agent.Create("Legacy", "");
#pragma warning disable CS0618 // 兼容旧数据的读取验证
        agent.ChatViewId = "aggregated";
#pragma warning restore CS0618
        agent.ChatViewProfileId.Should().BeNull();

        var resolved = service.ResolveForAgent(agent);

        resolved.Issue.Should().Be(ChatViewResolutionIssue.None);
        resolved.Profile.Id.Should().Be(ChatViewProfile.DefaultId);
        resolved.View.Should().BeSameAs(StandardView);
        resolved.Config.Should().BeOfType<StandardChatViewConfig>();

        // 旧字段只读不写：保存后从 Agent JSON 中消失，下次加载仍走默认配置文件。
        agent.Save(kv);
        var json = kv.Read("Agents", agent.Guid.ToString());
        json.Should().NotContain("\"ChatViewId\"");
        json.Should().Contain("\"ChatViewProfileId\":null");
    }

    [Fact]
    public void CreateAndUpdateProfile_ResolvesTypedConfigForAgent()
    {
        var kv = new MemoryKV();
        var service = CreateService(kv);

        var created = service.Create("Compact", "standard");
        created.Success.Should().BeTrue();
        var profile = created.Profile!;
        profile.Id.Should().NotBe(ChatViewProfile.DefaultId);
        ParseConfig(profile).ToolCallDisplayMode.Should().Be(StandardToolCallDisplayMode.Normal);

        var configured = new StandardChatViewConfig
        {
            ThinkingExpandedByDefault = true,
            ToolCallExpandedByDefault = true,
            ToolResultExpandedByDefault = true,
            ToolCallDisplayMode = StandardToolCallDisplayMode.Aggregated
        };
        profile.ConfigJson = ChatViewConfigCodec.Serialize(configured);
        var updated = service.Update(profile);
        updated.Success.Should().BeTrue();

        var agent = Agent.Create("A", "");
        agent.ChatViewProfileId = profile.Id;
        var resolved = service.ResolveForAgent(agent);
        resolved.Issue.Should().Be(ChatViewResolutionIssue.None);
        resolved.Profile.Id.Should().Be(profile.Id);
        resolved.View!.Id.Should().Be("standard");
        resolved.Config.Should().BeOfType<StandardChatViewConfig>().Which
            .Should().BeEquivalentTo(configured);

        // 持久化后的新服务实例能读回同样的配置。
        var reloaded = CreateService(kv).Resolve(profile.Id);
        reloaded.Issue.Should().Be(ChatViewResolutionIssue.None);
        reloaded.Config.Should().BeEquivalentTo(configured);
    }

    [Fact]
    public void Resolve_MissingProfile_FallsBackToDefaultWithWarning()
    {
        var service = CreateService(new MemoryKV());
        var agent = Agent.Create("A", "");
        agent.ChatViewProfileId = "deleted-profile";

        var resolved = service.ResolveForAgent(agent);

        resolved.Issue.Should().Be(ChatViewResolutionIssue.ProfileMissing);
        resolved.IssueDetail.Should().Be("deleted-profile");
        resolved.Profile.Id.Should().Be(ChatViewProfile.DefaultId);
        resolved.View!.Id.Should().Be("standard");
        resolved.Config.Should().BeOfType<StandardChatViewConfig>();
    }

    [Fact]
    public void Resolve_ProfileWithUnregisteredBaseView_FallsBackToDefaultProfileWithIssue()
    {
        var kv = new MemoryKV();
        var validDefault = new ChatViewProfile
        {
            Id = ChatViewProfile.DefaultId,
            Name = "Default",
            BaseViewId = "standard",
            ConfigJson = ChatViewConfigCodec.Serialize(new StandardChatViewConfig())
        };
        var broken = new ChatViewProfile
        {
            Id = "plugin-profile",
            Name = "Plugin profile",
            BaseViewId = "removed-plugin-view",
            ConfigJson = "{}"
        };
        ChatViewProfileStore.WriteAll(kv, [validDefault, broken]);

        var resolved = CreateService(kv).Resolve("plugin-profile");

        resolved.Issue.Should().Be(ChatViewResolutionIssue.BaseViewMissing);
        resolved.IssueDetail.Should().Contain("removed-plugin-view");
        resolved.Profile.Id.Should().Be(ChatViewProfile.DefaultId);
        resolved.View!.Id.Should().Be("standard");
        resolved.Config.Should().BeOfType<StandardChatViewConfig>();
    }

    [Fact]
    public void Resolve_ProfileWithInvalidConfig_FallsBackToDefaultProfileWithIssue()
    {
        var kv = new MemoryKV();
        var validDefault = new ChatViewProfile
        {
            Id = ChatViewProfile.DefaultId,
            Name = "Default",
            BaseViewId = "standard",
            ConfigJson = ChatViewConfigCodec.Serialize(new StandardChatViewConfig())
        };
        var broken = new ChatViewProfile
        {
            Id = "broken-config",
            Name = "Broken config",
            BaseViewId = "standard",
            ConfigJson = "{ not valid json"
        };
        ChatViewProfileStore.WriteAll(kv, [validDefault, broken]);

        var resolved = CreateService(kv).Resolve("broken-config");

        resolved.Issue.Should().Be(ChatViewResolutionIssue.ConfigInvalid);
        resolved.IssueDetail.Should().Contain("Broken config");
        resolved.Profile.Id.Should().Be(ChatViewProfile.DefaultId);
        resolved.View!.Id.Should().Be("standard");
        resolved.Config.Should().BeOfType<StandardChatViewConfig>();
    }

    [Fact]
    public void Resolve_DefaultProfileWithInvalidConfig_UsesDefaultConfigWithIssue()
    {
        var kv = new MemoryKV();
        ChatViewProfileStore.WriteAll(kv,
        [
            new ChatViewProfile
            {
                Id = ChatViewProfile.DefaultId,
                Name = "Default",
                BaseViewId = "standard",
                ConfigJson = """{"ToolCallDisplayMode":"NotAMode"}"""
            }
        ]);

        var resolved = CreateService(kv).Resolve(null);

        resolved.Issue.Should().Be(ChatViewResolutionIssue.ConfigInvalid);
        resolved.Profile.Id.Should().Be(ChatViewProfile.DefaultId);
        resolved.View!.Id.Should().Be("standard");
        var config = resolved.Config.Should().BeOfType<StandardChatViewConfig>().Which;
        config.ToolCallDisplayMode.Should().Be(StandardToolCallDisplayMode.Normal);
    }

    [Fact]
    public void Resolve_CorruptProfileStore_FallsBackToInMemoryDefaultWithIssue()
    {
        var kv = new MemoryKV();
        kv.Write(ChatViewProfileStore.SpaceId, ChatViewProfileStore.StoreKey, "{ broken store");
        var service = CreateService(kv);

        var resolved = service.Resolve(null);

        resolved.Issue.Should().Be(ChatViewResolutionIssue.ProfileStoreInvalid);
        resolved.IssueDetail.Should().NotBeNullOrWhiteSpace();
        resolved.Profile.Id.Should().Be(ChatViewProfile.DefaultId);
        resolved.View!.Id.Should().Be("standard");
        resolved.Config.Should().BeOfType<StandardChatViewConfig>();
        service.Invoking(s => s.GetAll()).Should().Throw<JsonException>();
    }

    [Fact]
    public void Delete_DefaultProfile_IsRejected_AndOthersCanBeDeleted()
    {
        var service = CreateService(new MemoryKV());

        var deleteDefault = service.Delete(ChatViewProfile.DefaultId);
        deleteDefault.Success.Should().BeFalse();
        deleteDefault.ErrorCode.Should().Be(ChatViewProfileErrorCode.DefaultProtected);

        var created = service.Create("Temporary", "standard");
        created.Success.Should().BeTrue();
        var deleted = service.Delete(created.Profile!.Id);
        deleted.Success.Should().BeTrue();

        var all = service.GetAll();
        all.Should().ContainSingle(p => p.Id == ChatViewProfile.DefaultId);
        service.Delete(created.Profile.Id).ErrorCode.Should().Be(ChatViewProfileErrorCode.NotFound);
    }

    [Fact]
    public void CreateAndUpdate_RejectInvalidNameBaseViewAndConfigExplicitly()
    {
        var service = CreateService(new MemoryKV());

        service.Create("  ", "standard").ErrorCode.Should().Be(ChatViewProfileErrorCode.InvalidName);
        service.Create("P", "missing-view").ErrorCode.Should().Be(ChatViewProfileErrorCode.UnknownBaseView);

        var created = service.Create("P", "standard");
        var profile = created.Profile!;
        var originalJson = profile.ConfigJson;
        profile.Name = " ";
        service.Update(profile).ErrorCode.Should().Be(ChatViewProfileErrorCode.InvalidName);

        profile.Name = "P";
        profile.BaseViewId = "missing-view";
        service.Update(profile).ErrorCode.Should().Be(ChatViewProfileErrorCode.UnknownBaseView);

        profile.BaseViewId = "standard";
        profile.ConfigJson = "{ not json";
        service.Update(profile).ErrorCode.Should().Be(ChatViewProfileErrorCode.InvalidConfig);

        // 失败的操作不得写回或改变已保存的配置。
        var reloaded = service.GetById(profile.Id)!;
        reloaded.ConfigJson.Should().Be(originalJson);
        ParseConfig(reloaded).ToolCallDisplayMode.Should().Be(StandardToolCallDisplayMode.Normal);
    }

    private sealed class MemoryKV : IKVDataService
    {
        private readonly Dictionary<(string Space, string Key), string> _store = new();

        public string? Read(string spaceId, string key)
            => _store.TryGetValue((spaceId, key), out var value) ? value : null;

        public void Write(string spaceId, string key, string value)
            => _store[(spaceId, key)] = value;
    }

    private sealed class StubRegistry(params ChatViewInfo[] views) : IChatViewRegistry
    {
        public IReadOnlyList<ChatViewInfo> GetAll() => views;

        public ChatViewInfo? GetById(string? id)
            => string.IsNullOrWhiteSpace(id) ? null : views.FirstOrDefault(v => v.Id == id);

        public ChatViewInfo? GetDefault()
            => views.FirstOrDefault(v => v.IsDefault) ?? views.FirstOrDefault();
    }
}
