using System.Reflection;
using Newtonsoft.Json;
using SharperLLM.Util;
using ShimmerChatBuiltin.NodeBasic.PostGeneration;
using ShimmerChatBuiltin.Tests.Generation.Nodes;
using ShimmerChatBuiltin.Tests.SubAgent;
using ShimmerChatBuiltin.Tokenization;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.Tokenization;

public class TokenizerProfileStoreTests
{
    private static FakeKVDataService KvWithLegacy(string path)
    {
        var kv = new FakeKVDataService();
        kv.Write("Tokenize", "local_vocab_path", path);
        return kv;
    }

    [Fact]
    public void EnsureMigrated_FromLegacyPath_CreatesDefaultProfile()
    {
        var kv = KvWithLegacy("models/tokenizer.json");

        var profiles = TokenizerProfileStore.EnsureMigrated(kv, out var error);

        error.Should().BeNull();
        profiles.Should().ContainSingle();
        profiles[0].Id.Should().Be(TokenizerProfileStore.DefaultProfileId);
        profiles[0].Name.Should().Be("Default");
        profiles[0].ModelPath.Should().Be("models/tokenizer.json");
        TokenizerProfileStore.GetActiveId(kv).Should().Be(TokenizerProfileStore.DefaultProfileId);

        // 再次读取必须幂等：profiles 已写入，不再重复迁移。
        var again = TokenizerProfileStore.EnsureMigrated(kv, out var secondError);
        secondError.Should().BeNull();
        again.Should().ContainSingle();
        again[0].Id.Should().Be(TokenizerProfileStore.DefaultProfileId);
    }

    [Fact]
    public void EnsureMigrated_SavedEmptyProfiles_DoesNotResurrectLegacyPath()
    {
        var kv = KvWithLegacy("models/tokenizer.json");
        TokenizerProfileStore.Save(kv, []);
        TokenizerProfileStore.SetActive(kv, string.Empty);

        var profiles = TokenizerProfileStore.EnsureMigrated(kv, out var error);

        error.Should().BeNull();
        profiles.Should().BeEmpty();
        TokenizerProfileStore.GetActiveId(kv).Should().BeEmpty();
    }

    [Fact]
    public void EnsureMigrated_NoLegacyPath_ReturnsEmptyWithoutError()
    {
        var kv = new FakeKVDataService();

        var profiles = TokenizerProfileStore.EnsureMigrated(kv, out var error);

        profiles.Should().BeEmpty();
        error.Should().BeNull();
    }

    [Fact]
    public void Load_CorruptJson_ReturnsExplicitError()
    {
        var kv = new FakeKVDataService();
        kv.Write("Tokenize", "profiles", "{ not a json list");

        var profiles = TokenizerProfileStore.Load(kv, out var error);

        profiles.Should().BeEmpty();
        error.Should().Contain("损坏");

        var load = TokenizerAccess.Load(kv);
        load.Success.Should().BeFalse();
        load.Failure.Should().Be(TokenizerLoadFailure.ConfigInvalid);
        load.Detail.Should().Contain("损坏");
    }

    [Fact]
    public void Load_DuplicateIds_ReturnsExplicitError()
    {
        var kv = new FakeKVDataService();
        kv.Write("Tokenize", "profiles", JsonConvert.SerializeObject(new[]
        {
            new TokenizerProfile { Id = "same", Name = "A", ModelPath = "a.json" },
            new TokenizerProfile { Id = "same", Name = "B", ModelPath = "b.json" }
        }));

        var profiles = TokenizerProfileStore.Load(kv, out var error);

        profiles.Should().BeEmpty();
        error.Should().Contain("重复");
        TokenizerAccess.Load(kv).Failure.Should().Be(TokenizerLoadFailure.ConfigInvalid);
    }

    [Fact]
    public void Validate_RejectsEmptyIdAndNullFields()
    {
        TokenizerProfileStore.Validate([new TokenizerProfile { Id = "", Name = "A", ModelPath = "a.json" }])
            .Should().Contain("ID");
        TokenizerProfileStore.Validate([new TokenizerProfile { Id = "a", Name = null!, ModelPath = "a.json" }])
            .Should().Contain("名称");
        TokenizerProfileStore.Validate([new TokenizerProfile { Id = "a", Name = "A", ModelPath = null! }])
            .Should().Contain("模型路径");
        TokenizerProfileStore.Validate(null).Should().NotBeNull();
    }

    [Fact]
    public void Save_InvalidProfiles_ThrowsExplicitly()
    {
        var kv = new FakeKVDataService();
        var profiles = new[]
        {
            new TokenizerProfile { Id = "a", Name = "A", ModelPath = "a.json" },
            new TokenizerProfile { Id = "a", Name = "B", ModelPath = "b.json" }
        };

        var act = () => TokenizerProfileStore.Save(kv, profiles);

        act.Should().Throw<ArgumentException>().WithMessage("*重复*");
        kv.Read("Tokenize", "profiles").Should().BeNull();
    }

    [Fact]
    public void Profile_PinnedSurvivesRoundTripAndCloneGetsNewId()
    {
        var profile = new TokenizerProfile { Id = "a", Name = "A", ModelPath = "a.json" };
        profile.Pinned.Should().BeFalse();

        var kv = new FakeKVDataService();
        profile.Pinned = true;
        TokenizerProfileStore.Save(kv, [profile]);
        var loaded = TokenizerProfileStore.Load(kv, out var error);

        error.Should().BeNull();
        loaded.Should().ContainSingle();
        loaded[0].Pinned.Should().BeTrue();
        loaded[0].ModelPath.Should().Be("a.json");

        var clone = profile.Clone();
        clone.Id.Should().BeEmpty("the caller assigns a fresh id when cloning");
        clone.Pinned.Should().BeTrue();
        clone.ModelPath.Should().Be(profile.ModelPath);
    }
}

public class TokenizerProfileOptionsProviderTests
{
    private static IServiceProvider Services(IKVDataService? kv)
    {
        var services = new TestServices();
        services.Add(typeof(ILocService), new KeyLoc());
        if (kv is not null) services.Add(typeof(IKVDataService), kv);
        return services;
    }

    [Fact]
    public void Options_MarkActiveProfileAndExposeModelPath()
    {
        var kv = new FakeKVDataService();
        TokenizerProfileStore.Save(kv,
        [
            new TokenizerProfile { Id = "a", Name = "Alpha", ModelPath = "models/a.json" },
            new TokenizerProfile { Id = "b", Name = "Beta", ModelPath = "models/b.json" }
        ]);
        TokenizerProfileStore.SetActive(kv, "b");

        var options = new TokenizerProfileOptionsProvider().GetOptions(Services(kv));

        options.Should().HaveCount(2);
        var active = options.Single(o => o.Value == "b");
        active.Label.Should().Contain("Beta").And.Contain("★");
        active.Description.Should().Be("models/b.json");
        active.SearchTerms.Should().Contain("b");
        active.SearchTerms.Should().Contain("models/b.json");

        var other = options.Single(o => o.Value == "a");
        other.Label.Should().NotContain("★");
    }

    [Fact]
    public void Options_EmptyStore_ReturnsEmpty()
    {
        new TokenizerProfileOptionsProvider().GetOptions(Services(new FakeKVDataService()))
            .Should().BeEmpty();
    }

    [Fact]
    public void Options_CorruptStoreOrMissingService_ReturnsEmpty()
    {
        var kv = new FakeKVDataService();
        kv.Write("Tokenize", "profiles", "{ broken");

        new TokenizerProfileOptionsProvider().GetOptions(Services(kv)).Should().BeEmpty();
        new TokenizerProfileOptionsProvider().GetOptions(Services(null)).Should().BeEmpty();
    }

    [Fact]
    public void Nodes_ReferenceTokenizerOptionsProvider()
    {
        var fragmentTrim = typeof(FragmentTrimNode)
            .GetProperty(nameof(FragmentTrimNode.TokenizerProfileId))!
            .GetCustomAttribute<NodePropertyAttribute>()!;
        fragmentTrim.OptionsKey.Should().Be(new TokenizerProfileOptionsProvider().Key);

        var post = typeof(PostContextLengthFromTokenizerNode)
            .GetProperty(nameof(PostContextLengthFromTokenizerNode.TokenizerProfileId))!
            .GetCustomAttribute<NodePropertyAttribute>()!;
        post.OptionsKey.Should().Be(new TokenizerProfileOptionsProvider().Key);
    }

    private sealed class TestServices : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = new();

        public void Add(Type type, object instance) => _map[type] = instance;

        public object? GetService(Type serviceType) =>
            _map.TryGetValue(serviceType, out var value) ? value : null;
    }

    private sealed class KeyLoc : ILocService
    {
        public string CurrentCulture => "zh-CN";
        public IReadOnlyList<string> SupportedCultures => ["zh-CN", "en-US"];
        public string this[string key] => key;
        public string Format(string key, params object[] args) => $"{key}|{string.Join(",", args)}";
        public string Format(string key, params (string name, object value)[] args) => key;
        public void SetCulture(string culture) { }
    }
}

public class FragmentTrimTokenizerTests : NodeTestBase
{
    private sealed class TempTokenizerFile : IDisposable
    {
        private readonly string _directory;
        public string Path { get; }

        public TempTokenizerFile()
        {
            _directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "shimmer-tokenizer-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "tokenizer.json");
            File.WriteAllText(Path, """
            {
              "version": "1.0",
              "truncation": null,
              "padding": null,
              "added_tokens": [],
              "normalizer": null,
              "pre_tokenizer": { "type": "Whitespace" },
              "post_processor": null,
              "decoder": null,
              "model": {
                "type": "WordLevel",
                "vocab": { "[UNK]": 0, "hello": 1, "world": 2, "hi": 3 },
                "unk_token": "[UNK]"
              }
            }
            """);
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }

    private void SetupProfiles(string? activeId, params TokenizerProfile[] profiles)
    {
        KvMock.Setup(k => k.Read("Tokenize", "profiles")).Returns(JsonConvert.SerializeObject(profiles));
        KvMock.Setup(k => k.Read("Tokenize", "active")).Returns(activeId);
    }

    private PreNodeExecutionContext CreateTrimContext()
    {
        var ctx = CreateContext();
        ctx.Env.Transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = "hello world" },
            From = PromptBuilder.From.system
        });
        ctx.Env.Transient.Fragments.Add(new ContextSegment
        {
            Message = new ChatMessage { Content = "hello" },
            From = PromptBuilder.From.user
        });
        return ctx;
    }

    [Fact]
    public async Task TokenBudget_ExplicitProfile_IsUsedForTrimming()
    {
        using var tokenizerFile = new TempTokenizerFile();
        var missing = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "shimmer-missing-" + Guid.NewGuid().ToString("N") + ".json");
        SetupProfiles("default",
            new TokenizerProfile { Id = "default", Name = "Default", ModelPath = missing },
            new TokenizerProfile { Id = "pinned", Name = "Pinned", ModelPath = tokenizerFile.Path });
        var ctx = CreateTrimContext();
        var node = new FragmentTrimNode { TokenBudget = 0, TokenizerProfileId = "pinned" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.Transient.Fragments.Should().ContainSingle()
            .Which.Message.Content.Should().Be("hello world");
    }

    [Fact]
    public async Task TokenBudget_ExplicitProfileMissing_FailsExplicitly()
    {
        using var tokenizerFile = new TempTokenizerFile();
        SetupProfiles("default",
            new TokenizerProfile { Id = "default", Name = "Default", ModelPath = tokenizerFile.Path });
        var ctx = CreateTrimContext();
        var node = new FragmentTrimNode { TokenBudget = 0, TokenizerProfileId = "missing" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        ctx.Env.Transient.Fragments.Should().HaveCount(2);
    }

    [Fact]
    public async Task LatestNMode_DoesNotRequireTokenizerConfig()
    {
        var ctx = CreateTrimContext();
        var node = new FragmentTrimNode
        {
            Mode = TrimMode.LatestN,
            Count = 1,
            TokenizerProfileId = "missing"
        };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.Transient.Fragments.Should().HaveCount(2);
    }

    [Fact]
    public async Task TokenBudget_NoProfiles_FailsWithConfigNotFound()
    {
        var ctx = CreateTrimContext();
        var node = new FragmentTrimNode { TokenBudget = 0 };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        ctx.Env.Transient.Fragments.Should().HaveCount(2);
    }
}
