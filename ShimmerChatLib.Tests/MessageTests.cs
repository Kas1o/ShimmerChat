using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharperLLM.API;
using SharperLLM.Util;

namespace ShimmerChatLib.Tests;

public class MessageTests
{
    private static Message CreateTestMessage(string sender = Sender.AI, string content = "test content")
    {
        return new Message
        {
            sender = sender,
            timestamp = new DateTime(2025, 6, 4, 12, 0, 0, DateTimeKind.Utc),
            Content = content
        };
    }

    [Fact]
    public void NewMessage_HasUniqueGuid()
    {
        var msg1 = new Message { sender = Sender.AI, timestamp = DateTime.UtcNow };
        var msg2 = new Message { sender = Sender.AI, timestamp = DateTime.UtcNow };

        msg1.Id.Should().NotBe(msg2.Id);
        msg1.Children.Should().BeEmpty();
        msg1.ParentId.Should().BeNull();
        msg1.ActiveChildId.Should().BeNull();
    }

    [Fact]
    public void NewMessage_HasCompletedState()
    {
        var msg = CreateTestMessage();
        msg.GenerationState.Should().Be(MessageGenerationState.Completed);
    }

    [Fact]
    public void Content_Setter_TriggersContentChangedOnlyWhenDifferent()
    {
        var msg = CreateTestMessage(content: "initial");
        using var monitor = msg.Monitor();

        msg.Content = "initial";
        monitor.Should().NotRaise(nameof(Message.ContentChanged));

        msg.Content = "changed";
        monitor.Should().Raise(nameof(Message.ContentChanged));
        msg.Content.Should().Be("changed");
    }

    [Fact]
    public void ApplyChatMessage_CopiesAllContentFields()
    {
        var msg = CreateTestMessage();
        var calls = new List<ToolCall> { new() { id = "c1", name = "tool", arguments = "{}" } };

        msg.ApplyChatMessage(new ChatMessage
        {
            Content = "new",
            thinking = "thought",
            id = "api-id",
            toolCalls = calls,
            CustomProperties = new Dictionary<string, object> { ["temperature"] = 0.2 },
            ProviderData = new Dictionary<string, string> { ["gemini.thoughtSignature"] = "sig" },
            GenerationMetadata = new Dictionary<string, object> { ["finish_reason"] = "stop" }
        });

        msg.Content.Should().Be("new");
        msg.Thinking.Should().Be("thought");
        msg.ApiMessageId.Should().Be("api-id");
        msg.ToolCalls.Should().ContainSingle(call => call.id == "c1");
        msg.CustomProperties!["temperature"].Should().Be(0.2);
        msg.ProviderData!["gemini.thoughtSignature"].Should().Be("sig");
        msg.GenerationMetadata!["finish_reason"].Should().Be("stop");
        msg.ToolCalls.Should().NotBeSameAs(calls);
    }

    [Fact]
    public void ApplyChatMessage_WithReplaceImages_CopiesContentImagesIntoAttachments()
    {
        var msg = CreateTestMessage();
        msg.ApplyChatMessage(new ChatMessage
        {
            Content = "with image",
            Images = [ChatImage.FromBase64("QUJD", "image/png")]
        }, replaceImages: true);

        msg.Images.Should().ContainSingle(image => image.Base64 == "QUJD" && image.MimeType == "image/png");
    }

    [Fact]
    public void CloneNode_DeepCopiesStateButNotTreeRelations()
    {
        var msg = CreateTestMessage();
        msg.ApplyChatMessage(new ChatMessage
        {
            Content = "hello",
            thinking = "think",
            toolCalls = [new ToolCall { id = "c1", name = "tool", arguments = "{}" }]
        });
        msg.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        msg.Metadata["k"] = "v";
        msg.ParentId = Guid.NewGuid();
        msg.Children.Add(Guid.NewGuid());
        msg.ActiveChildId = msg.Children[0];

        var clone = msg.CloneNode();

        clone.Id.Should().Be(msg.Id);
        clone.Content.Should().Be("hello");
        clone.Thinking.Should().Be("think");
        clone.ToolCalls.Should().NotBeSameAs(msg.ToolCalls);
        clone.Images.Should().NotBeSameAs(msg.Images);
        clone.Metadata.Should().NotBeSameAs(msg.Metadata);
        clone.ParentId.Should().BeNull();
        clone.Children.Should().BeEmpty();
        clone.ActiveChildId.Should().BeNull();
    }

    [Fact]
    public void GenerationState_Transition_TriggersEvent()
    {
        var msg = CreateTestMessage();
        using var monitor = msg.Monitor();

        msg.GenerationState = MessageGenerationState.Generating;

        monitor.Should().Raise(nameof(Message.GenerationStateChanged));
    }

    [Fact]
    public void GenerationState_AlwaysFiresEvent()
    {
        var msg = CreateTestMessage();
        using var monitor = msg.Monitor();

        msg.GenerationState = MessageGenerationState.Generating;

        monitor.Should().Raise(nameof(Message.GenerationStateChanged));
    }

    [Fact]
    public void IsStreaming_True_WhenGenerating()
    {
        var msg = CreateTestMessage();

        msg.GenerationState = MessageGenerationState.Generating;
        msg.IsStreaming.Should().BeTrue();
        msg.IsGenerating.Should().BeTrue();

        msg.GenerationState = MessageGenerationState.Regenerating;
        msg.IsStreaming.Should().BeTrue();
        msg.IsGenerating.Should().BeTrue();
    }

    [Fact]
    public void IsStreaming_False_WhenCompleted()
    {
        var msg = CreateTestMessage();
        msg.GenerationState = MessageGenerationState.Completed;

        msg.IsStreaming.Should().BeFalse();
        msg.IsGenerating.Should().BeFalse();
    }

    [Fact]
    public void IsStreaming_Set_True_WasCompleted()
    {
        var msg = CreateTestMessage();
        msg.IsStreaming = true;

        msg.GenerationState.Should().Be(MessageGenerationState.Generating);
    }

    [Fact]
    public void IsStreaming_Set_False_ReturnsToCompleted()
    {
        var msg = CreateTestMessage();
        msg.GenerationState = MessageGenerationState.Generating;
        msg.IsStreaming = false;

        msg.GenerationState.Should().Be(MessageGenerationState.Completed);
    }

    [Fact]
    public void StreamingStateChanged_BackwardCompat_Works()
    {
        var msg = CreateTestMessage();
        var eventFired = false;
        msg.StreamingStateChanged += (_, _) => eventFired = true;

        msg.GenerationState = MessageGenerationState.Generating;

        eventFired.Should().BeTrue();
    }

    [Fact]
    public void JsonSerialization_Roundtrip_PreservesCompleteStateAndTreeFields()
    {
        var msg = CreateTestMessage(content: "hello world");
        msg.ApplyChatMessage(new ChatMessage
        {
            Content = "hello world",
            thinking = "thought",
            id = "api-id",
            toolCalls = [new ToolCall { id = "call-1", name = "search", arguments = "{}" }]
        });
        msg.Images = [MessageImage.FromFile("img.png", "image/png")];
        msg.Metadata["compact_test"] = "value";
        var childId = Guid.NewGuid();
        msg.ParentId = Guid.NewGuid();
        msg.Children.Add(childId);
        msg.ActiveChildId = childId;
        msg.GenerationState = MessageGenerationState.Generating;

        var json = JsonConvert.SerializeObject(msg);
        var jobj = JObject.Parse(json);
        jobj.ContainsKey("_versions").Should().BeFalse();
        jobj.ContainsKey("_currentVersionIndex").Should().BeFalse();
        jobj.ContainsKey("CurrentVersionIndex").Should().BeFalse();
        jobj.ContainsKey("Order").Should().BeFalse();

        var deserialized = JsonConvert.DeserializeObject<Message>(json)!;
        deserialized.Id.Should().Be(msg.Id);
        deserialized.sender.Should().Be(msg.sender);
        deserialized.timestamp.Should().Be(msg.timestamp);
        deserialized.Content.Should().Be("hello world");
        deserialized.Thinking.Should().Be("thought");
        deserialized.ApiMessageId.Should().Be("api-id");
        deserialized.ToolCalls.Should().ContainSingle(call => call.id == "call-1");
        deserialized.Images.Should().ContainSingle(image => image.FileName == "img.png");
        deserialized.Metadata["compact_test"].Should().Be("value");
        deserialized.ParentId.Should().Be(msg.ParentId);
        deserialized.Children.Should().Equal(childId);
        deserialized.ActiveChildId.Should().Be(childId);
        deserialized.GenerationState.Should().Be(MessageGenerationState.Generating);
    }

    [Fact]
    public void LegacyJson_WithVersions_DeserializesCurrentVersionAndKeepsMigrationSource()
    {
        var id = Guid.NewGuid();
        var json = $$"""
        {
          "Id": "{{id}}",
          "sender": "AI",
          "timestamp": "2025-06-04T12:00:00Z",
          "Order": 7,
          "_currentVersionIndex": 1,
          "_versions": [
            { "Content": "old", "thinking": "old-thought", "id": "api-1" },
            { "Content": "current", "thinking": "thought", "id": "api-2" }
          ],
          "Metadata": { "legacy": "yes" }
        }
        """;

        var msg = JsonConvert.DeserializeObject<Message>(json)!;

        msg.Id.Should().Be(id);
        msg.Content.Should().Be("current");
        msg.Thinking.Should().Be("thought");
        msg.ApiMessageId.Should().Be("api-2");
        msg.Metadata["legacy"].Should().Be("yes");
        msg.IsLegacyFormat.Should().BeTrue();
        msg.LegacyOrder.Should().Be(7);
        msg.LegacyCurrentVersionIndex.Should().Be(1);
        msg.LegacyVersions.Should().HaveCount(2);
        msg.LegacyVersions![0].Content.Should().Be("old");
    }

    [Fact]
    public void LegacyJson_WithSingleMessageProperty_DeserializesContent()
    {
        var json = """
        {
          "Id": "11111111-1111-1111-1111-111111111111",
          "sender": "User",
          "timestamp": "2025-06-04T12:00:00Z",
          "message": { "Content": "single", "id": "api-1" }
        }
        """;

        var msg = JsonConvert.DeserializeObject<Message>(json)!;

        msg.Content.Should().Be("single");
        msg.ApiMessageId.Should().Be("api-1");
        msg.IsLegacyFormat.Should().BeTrue();
    }

    [Fact]
    public void LegacyJson_ReserializationKeepsVersionsAndOrderForStoreMigration()
    {
        var id = Guid.NewGuid();
        var json = $$"""
        {
          "Id": "{{id}}",
          "sender": "AI",
          "timestamp": "2025-06-04T12:00:00Z",
          "Order": 3,
          "_currentVersionIndex": 0,
          "_versions": [
            { "Content": "first" },
            { "Content": "second" }
          ]
        }
        """;
        var msg = JsonConvert.DeserializeObject<Message>(json)!;

        var roundTrippedJson = JsonConvert.SerializeObject(msg);
        var jobj = JObject.Parse(roundTrippedJson);

        jobj["_versions"]!.Should().HaveCount(2);
        jobj["_currentVersionIndex"]!.Value<int>().Should().Be(0);
        jobj["Order"]!.Value<long>().Should().Be(3);
        var again = JsonConvert.DeserializeObject<Message>(roundTrippedJson)!;
        again.Content.Should().Be("first");
        again.LegacyVersions.Should().HaveCount(2);
    }

    [Fact]
    public void IsContinuation_DefaultFalse()
    {
        var msg = CreateTestMessage();
        msg.IsContinuation.Should().BeFalse();
    }

    [Fact]
    public void EmptyContent_IsAllowed()
    {
        var msg = CreateTestMessage(content: "");
        msg.Content.Should().BeEmpty();
        msg.Thinking.Should().BeNull();
        msg.ToolCalls.Should().BeNull();
    }
}
