using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.Util;
using ShimmerChatBuiltin.NodeBasic.PostGeneration;
using ShimmerChatBuiltin.Tokenization;
using ShimmerChatLib;
using ShimmerChatLib.Generation;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.PostGeneration;

public class PostContextLengthFromUsageNodeTests : PostNodeTestBase
{
    [Fact]
    public async Task OpenAIUsage_ReadsTotalTokensIntoSharedState()
    {
        var ctx = CreateContext(new ChatMessage
        {
            Content = "hi",
            GenerationMetadata = new Dictionary<string, object>
            {
                ["usage"] = JObject.Parse(
                    """{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3}""")
            }
        });
        var node = new PostContextLengthFromUsageNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.SharedState.Should().ContainKey("context_tokens");
        ctx.Env.SharedState["context_tokens"].Should().Be(3);
    }

    [Fact]
    public async Task OpenAIUsage_MissingMetadata_Fails()
    {
        var ctx = CreateContext(new ChatMessage { Content = "hi" });
        var node = new PostContextLengthFromUsageNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DataMissing);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task OpenAIUsage_MissingTotalTokens_Fails()
    {
        var ctx = CreateContext(new ChatMessage
        {
            Content = "hi",
            GenerationMetadata = new Dictionary<string, object>
            {
                ["usage"] = JObject.Parse("""{"prompt_tokens":1}""")
            }
        });
        var node = new PostContextLengthFromUsageNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DataMissing);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task OpenAIUsage_MalformedTotalTokens_Fails()
    {
        var ctx = CreateContext(new ChatMessage
        {
            Content = "hi",
            GenerationMetadata = new Dictionary<string, object>
            {
                ["usage"] = JObject.Parse("""{"total_tokens":"not-a-number"}""")
            }
        });
        var node = new PostContextLengthFromUsageNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParseError);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task EmptySharedStateKey_Fails()
    {
        var ctx = CreateContext(new ChatMessage { Content = "hi" });
        var node = new PostContextLengthFromUsageNode { SharedStateKey = " " };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
    }
}

public class PostFallbackExecuteNodeTests : PostNodeTestBase
{
    private sealed class StubPostNode : IPostGenerationNode
    {
        private readonly Func<PostNodeExecutionContext, Task<PostNodeResult>> _execute;

        public StubPostNode(Func<PostNodeExecutionContext, Task<PostNodeResult>> execute)
        {
            _execute = execute;
        }

        public Task<PostNodeResult> ExecuteAsync(PostNodeExecutionContext context) => _execute(context);
    }

    [Fact]
    public async Task FirstSuccess_StopsLaterBranches()
    {
        var calls = new List<string>();
        var node = new PostFallbackExecuteNode
        {
            FallbackList =
            [
                new PostGenerationNodeWrapper(new StubPostNode(_ =>
                {
                    calls.Add("first");
                    return Task.FromResult(PostNodeResult.Failure(NodeErrorCodes.DataMissing, "no usage"));
                })),
                new PostGenerationNodeWrapper(new StubPostNode(_ =>
                {
                    calls.Add("second");
                    return Task.FromResult(PostNodeResult.SuccessResult());
                })),
                new PostGenerationNodeWrapper(new StubPostNode(_ =>
                {
                    calls.Add("third");
                    return Task.FromResult(PostNodeResult.SuccessResult());
                }))
            ]
        };
        var ctx = CreateContext(new ChatMessage { Content = "hi" });

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        calls.Should().Equal("first", "second");
    }

    [Fact]
    public async Task AllBranchesFail_ReturnsFailureWithDetails()
    {
        var node = new PostFallbackExecuteNode
        {
            FallbackList =
            [
                new PostGenerationNodeWrapper(new StubPostNode(_ =>
                    Task.FromResult(PostNodeResult.Failure(NodeErrorCodes.DataMissing, "no usage")))),
                new PostGenerationNodeWrapper(new StubPostNode(_ =>
                    Task.FromResult(PostNodeResult.Failure(NodeErrorCodes.ConfigNotFound, "no tokenizer"))))
            ]
        };
        var ctx = CreateContext(new ChatMessage { Content = "hi" });

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.CommonError);
        result.Details.Should().Contain("DATA_MISSING").And.Contain("CONFIG_NOT_FOUND");
    }

    [Fact]
    public async Task EmptyList_Fails()
    {
        var node = new PostFallbackExecuteNode();
        var ctx = CreateContext(new ChatMessage { Content = "hi" });

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ParameterError);
    }
}

public class PostContextLengthFromTokenizerNodeTests : PostNodeTestBase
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

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private void SetupProfiles(string? activeId, params TokenizerProfile[] profiles)
    {
        KvMock.Setup(k => k.Read("Tokenize", "profiles")).Returns(JsonConvert.SerializeObject(profiles));
        KvMock.Setup(k => k.Read("Tokenize", "active")).Returns(activeId);
    }

    [Fact]
    public async Task CountsContextFragmentsAndResponse()
    {
        using var tokenizerFile = new TempTokenizerFile();
        SetupProfiles("default", new TokenizerProfile
        {
            Id = "default",
            Name = "Default",
            ModelPath = tokenizerFile.Path
        });
        var fragments = new List<ContextSegment>
        {
            new()
            {
                Message = new ChatMessage { Content = "hello world" },
                From = PromptBuilder.From.system
            },
            new()
            {
                Message = new ChatMessage { Content = "hello" },
                From = PromptBuilder.From.user
            }
        };
        var ctx = CreateContext(new ChatMessage { Content = "world hello" }, preFragments: fragments);
        var node = new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.SharedState["context_tokens"].Should().Be(5);
    }

    [Fact]
    public async Task MissingTokenizerConfig_Fails()
    {
        KvMock.Setup(k => k.Read("Tokenize", "profiles")).Returns((string?)null);
        KvMock.Setup(k => k.Read("Tokenize", "local_vocab_path")).Returns((string?)null);
        var ctx = CreateContext(new ChatMessage { Content = "hi" });
        var node = new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingTokenizerFile_Fails()
    {
        var missing = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "shimmer-missing-" + Guid.NewGuid().ToString("N") + ".json");
        SetupProfiles("default", new TokenizerProfile { Id = "default", Name = "Default", ModelPath = missing });
        var ctx = CreateContext(new ChatMessage { Content = "hi" });
        var node = new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task Fallback_UsageMissing_UsesTokenizer()
    {
        using var tokenizerFile = new TempTokenizerFile();
        SetupProfiles("default", new TokenizerProfile
        {
            Id = "default",
            Name = "Default",
            ModelPath = tokenizerFile.Path
        });
        var fragments = new List<ContextSegment>
        {
            new()
            {
                Message = new ChatMessage { Content = "hello" },
                From = PromptBuilder.From.user
            }
        };
        var ctx = CreateContext(new ChatMessage { Content = "world" }, preFragments: fragments);
        var node = new PostFallbackExecuteNode
        {
            FallbackList =
            [
                new PostGenerationNodeWrapper(
                    new PostContextLengthFromUsageNode { SharedStateKey = "context_tokens" }),
                new PostGenerationNodeWrapper(
                    new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" })
            ]
        };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.SharedState["context_tokens"].Should().Be(2);
    }

    [Fact]
    public async Task LegacySinglePath_IsMigratedAndStillWorks()
    {
        using var tokenizerFile = new TempTokenizerFile();
        KvMock.Setup(k => k.Read("Tokenize", "profiles")).Returns((string?)null);
        KvMock.Setup(k => k.Read("Tokenize", "local_vocab_path")).Returns(tokenizerFile.Path);
        // Moq 不保存 Write 结果；模拟真实存储在迁移时同时写入的 active 值。
        KvMock.Setup(k => k.Read("Tokenize", "active")).Returns("default");
        var ctx = CreateContext(new ChatMessage { Content = "hello" });
        var node = new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.SharedState["context_tokens"].Should().Be(1);
        KvMock.Verify(k => k.Write("Tokenize", "profiles", It.Is<string>(s => s.Contains("default"))), Times.Once);
        KvMock.Verify(k => k.Write("Tokenize", "active", "default"), Times.Once);
    }

    [Fact]
    public async Task ExplicitProfile_OverridesUnavailableActiveProfile()
    {
        using var tokenizerFile = new TempTokenizerFile();
        var missing = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "shimmer-missing-" + Guid.NewGuid().ToString("N") + ".json");
        SetupProfiles("default",
            new TokenizerProfile { Id = "default", Name = "Default", ModelPath = missing },
            new TokenizerProfile { Id = "pinned", Name = "Pinned", ModelPath = tokenizerFile.Path });
        var ctx = CreateContext(new ChatMessage { Content = "hello" });
        var node = new PostContextLengthFromTokenizerNode
        {
            SharedStateKey = "context_tokens",
            TokenizerProfileId = "pinned"
        };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeTrue();
        ctx.Env.SharedState["context_tokens"].Should().Be(1);
    }

    [Fact]
    public async Task ExplicitProfileMissing_FailsWithoutFallingBackToActive()
    {
        using var tokenizerFile = new TempTokenizerFile();
        SetupProfiles("default",
            new TokenizerProfile { Id = "default", Name = "Default", ModelPath = tokenizerFile.Path });
        var ctx = CreateContext(new ChatMessage { Content = "hello" });
        var node = new PostContextLengthFromTokenizerNode
        {
            SharedStateKey = "context_tokens",
            TokenizerProfileId = "missing"
        };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task ActiveProfileMissing_Fails()
    {
        using var tokenizerFile = new TempTokenizerFile();
        SetupProfiles("gone",
            new TokenizerProfile { Id = "default", Name = "Default", ModelPath = tokenizerFile.Path });
        var ctx = CreateContext(new ChatMessage { Content = "hello" });
        var node = new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.ConfigNotFound);
        ctx.Env.SharedState.Should().BeEmpty();
    }

    [Fact]
    public async Task CorruptProfileStore_FailsExplicitly()
    {
        KvMock.Setup(k => k.Read("Tokenize", "profiles")).Returns("{ not a list");
        var ctx = CreateContext(new ChatMessage { Content = "hello" });
        var node = new PostContextLengthFromTokenizerNode { SharedStateKey = "context_tokens" };

        var result = await node.ExecuteAsync(ctx);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(NodeErrorCodes.DataMissing);
        ctx.Env.SharedState.Should().BeEmpty();
    }
}

public class PostIfNumericComparisonTests : PostNodeTestBase
{
    [Fact]
    public async Task SharedState_GreaterThanOrEqual_RunsThen()
    {
        var state = new Dictionary<string, object> { ["context_tokens"] = 8000 };
        var ctx = CreateContext(new ChatMessage { Content = "hi" }, sharedState: state);
        var node = new PostIfNode
        {
            Source = PostConditionSource.SharedState,
            SharedStateKey = "context_tokens",
            Operator = PostConditionOperator.GreaterThanOrEqual,
            Value = "8000",
            Then = new PostGenerationNodeWrapper(
                new PostLoopDirectiveNode { Directive = PostLoopDirective.Continue })
        };

        await node.ExecuteAsync(ctx);

        ctx.Env.LoopDirective.Should().Be(PostLoopDirective.Continue);
    }

    [Fact]
    public async Task SharedState_GreaterThan_DoesNotMatchBelowThreshold()
    {
        var state = new Dictionary<string, object> { ["context_tokens"] = 7999 };
        var ctx = CreateContext(new ChatMessage { Content = "hi" }, sharedState: state);
        var node = new PostIfNode
        {
            Source = PostConditionSource.SharedState,
            SharedStateKey = "context_tokens",
            Operator = PostConditionOperator.GreaterThan,
            Value = "8000",
            Then = new PostGenerationNodeWrapper(
                new PostLoopDirectiveNode { Directive = PostLoopDirective.Continue })
        };

        await node.ExecuteAsync(ctx);

        ctx.Env.LoopDirective.Should().Be(PostLoopDirective.Stop);
    }
}
