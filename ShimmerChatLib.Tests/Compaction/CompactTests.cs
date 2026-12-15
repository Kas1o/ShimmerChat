using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.Util;
using ShimmerChatLib.Compaction;

namespace ShimmerChatLib.Tests.Compaction;

public class CompactTests
{
    private static Message Msg(
        string content,
        string sender = Sender.User,
        long order = 0,
        DateTime? timestamp = null) => new()
    {
        message = new ChatMessage { Content = content },
        sender = sender,
        Order = order,
        timestamp = timestamp ?? new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static CompactData NewData(Message[] prefix, string text = "summary")
    {
        return new CompactData
        {
            Text = text,
            Source = CompactSources.PreGenerationAuto,
            Hash = CompactHash.Compute(prefix),
            CompressedCount = prefix.Length,
            CompressedThroughMessageId = prefix.Length > 0 ? prefix[^1].Id.ToString() : null,
            CreatedAtUtc = new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc)
        };
    }

    [Fact]
    public void Metadata_RoundTripsThroughMessageJson()
    {
        var prefix = new[] { Msg("hi", order: 0) };
        var anchor = Msg("summary", Sender.System, order: 1);
        var original = NewData(prefix);

        CompactMetadata.Write(anchor, original);

        var json = JsonConvert.SerializeObject(anchor);
        var loaded = JsonConvert.DeserializeObject<Message>(json)!;

        CompactMetadata.HasCompact(loaded).Should().BeTrue();
        CompactMetadata.TryRead(loaded, out var data, out var error).Should().BeTrue(error);
        data!.Text.Should().Be(original.Text);
        data.Source.Should().Be(original.Source);
        data.Hash.Should().Be(original.Hash);
        data.CompressedCount.Should().Be(original.CompressedCount);
        data.CompressedThroughMessageId.Should().Be(original.CompressedThroughMessageId);
        data.CreatedAtUtc.Should().Be(original.CreatedAtUtc);
    }

    [Fact]
    public void OldMessageWithoutMetadata_DeserializesToEmptyDictionary()
    {
        var json = JsonConvert.SerializeObject(Msg("old"));
        var jobj = JObject.Parse(json);
        jobj.Remove(nameof(Message.Metadata));

        var loaded = JsonConvert.DeserializeObject<Message>(jobj.ToString())!;

        loaded.Metadata.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void Hash_ChangesWhenCompressedContentChanges()
    {
        var first = Msg("hello", order: 0);
        var before = CompactHash.Compute([first]);

        first.message = new ChatMessage { Content = "hello again" };

        CompactHash.Compute([first]).Should().NotBe(before);
    }

    [Fact]
    public void Hash_StableAcrossJsonRoundTripAndIgnoresGenerationState()
    {
        var message = Msg("hello", order: 0);
        var before = CompactHash.Compute([message]);

        message.GenerationState = MessageGenerationState.PostProcessing;
        var json = JsonConvert.SerializeObject(message);
        var loaded = JsonConvert.DeserializeObject<Message>(json)!;

        CompactHash.Compute([loaded]).Should().Be(before);
    }

    [Fact]
    public void Hash_IncludesToolCallsAndCustomProperties()
    {
        var message = Msg("", Sender.AI, order: 0);
        message.message.toolCalls =
        [
            new SharperLLM.API.ToolCall { id = "call-1", name = "search", arguments = "{}" }
        ];
        var before = CompactHash.Compute([message]);

        message.message.CustomProperties = new Dictionary<string, object> { ["temperature"] = 0.2 };

        CompactHash.Compute([message]).Should().NotBe(before);
    }

    [Fact]
    public void TryFindLatest_FindsAnchorAndVerifiesHash()
    {
        var m1 = Msg("one", order: 0);
        var m2 = Msg("two", sender: Sender.AI, order: 1);
        var anchor = Msg("summary", Sender.System, order: 2);
        CompactMetadata.Write(anchor, NewData([m1, m2]));
        var messages = new[] { m1, m2, anchor };

        CompactHistory.TryFindLatest(messages, out var found, out var error).Should().BeTrue(error);
        found!.Index.Should().Be(2);
        CompactHistory.Verify(found, messages, out error).Should().BeTrue(error);
    }

    [Fact]
    public void Verify_FailsWhenPrefixChanges()
    {
        var m1 = Msg("one", order: 0);
        var m2 = Msg("two", sender: Sender.AI, order: 1);
        var anchor = Msg("summary", Sender.System, order: 2);
        CompactMetadata.Write(anchor, NewData([m1, m2]));
        m1.message = new ChatMessage { Content = "edited" };

        CompactHistory.TryFindLatest([m1, m2, anchor], out var found, out _).Should().BeTrue();
        CompactHistory.Verify(found!, [m1, m2, anchor], out var error).Should().BeFalse();
        error.Should().Contain("hash mismatch");
    }

    [Fact]
    public void Verify_FailsWhenCountOrLastIdDoesNotMatch()
    {
        var m1 = Msg("one", order: 0);
        var m2 = Msg("two", sender: Sender.AI, order: 1);
        var anchor = Msg("summary", Sender.System, order: 2);
        var data = NewData([m1, m2]);
        data.CompressedCount = 1;
        CompactMetadata.Write(anchor, data);

        CompactHistory.TryFindLatest([m1, m2, anchor], out var found, out _).Should().BeTrue();
        CompactHistory.Verify(found!, [m1, m2, anchor], out var error).Should().BeFalse();
        error.Should().Contain("compressed_count");
    }

    [Fact]
    public void TryFindLatest_CorruptLatestAnchor_FailsInsteadOfFallingBack()
    {
        var oldAnchor = Msg("old summary", Sender.System, order: 1);
        CompactMetadata.Write(oldAnchor, NewData([Msg("old", order: 0)]));
        var newAnchor = Msg("new summary", Sender.System, order: 3);
        newAnchor.Metadata[CompactMetadata.MetadataKey] = "{not-json";

        CompactHistory.TryFindLatest([Msg("old", order: 0), oldAnchor, Msg("new", order: 2), newAnchor],
            out var anchor, out var error).Should().BeFalse();
        anchor.Should().BeNull();
        error.Should().Contain(CompactMetadata.MetadataKey);
    }

    [Fact]
    public void TryRead_InvalidData_ReportsError()
    {
        var message = Msg("x");
        message.Metadata[CompactMetadata.MetadataKey] = "{}";

        CompactMetadata.TryRead(message, out var data, out var error).Should().BeFalse();
        data.Should().BeNull();
        error.Should().Contain("text");
    }
}
