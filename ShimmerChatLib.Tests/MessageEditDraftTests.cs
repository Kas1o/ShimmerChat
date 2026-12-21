using FluentAssertions;
using SharperLLM.API;
using ShimmerChatLib.ChatView;

namespace ShimmerChatLib.Tests;

public class MessageEditDraftTests
{
    private static Message NewMessage(string sender = Sender.User, string content = "original") => new()
    {
        sender = sender,
        timestamp = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Content = content
    };

    [Fact]
    public void FromMessage_ClonesMutableCollections()
    {
        var message = NewMessage();
        message.ToolCalls = [new ToolCall { name = "tool", id = "call", arguments = "{}", index = 0 }];
        message.Images = [MessageImage.FromBase64("QUJD", "image/png")];
        message.Metadata["k"] = "v";
        message.CustomProperties = new Dictionary<string, object> { ["c"] = "d" };
        message.ProviderData = new Dictionary<string, string> { ["p"] = "v" };
        message.GenerationMetadata = new Dictionary<string, object> { ["g"] = 1 };

        var draft = MessageEditDraft.FromMessage(message);
        draft.Content = "changed";
        draft.ToolCalls![0].name = "changed";
        draft.Images![0].Base64 = "AAAA";
        draft.Metadata["k"] = "changed";
        draft.CustomProperties!["c"] = "changed";
        draft.ProviderData!["p"] = "changed";
        draft.GenerationMetadata!["g"] = 2;

        message.Content.Should().Be("original");
        message.ToolCalls![0].name.Should().Be("tool");
        message.Images![0].Base64.Should().Be("QUJD");
        message.Metadata["k"].Should().Be("v");
        message.CustomProperties!["c"].Should().Be("d");
        message.ProviderData!["p"].Should().Be("v");
        message.GenerationMetadata!["g"].Should().Be(1);
    }

    [Fact]
    public void Validate_AcceptsCompleteDraft()
    {
        var chat = new Chat { Name = "test" };
        var message = NewMessage();
        chat.AddMessage(message);
        var draft = MessageEditDraft.FromMessage(message);
        draft.ToolCalls = [new ToolCall { name = "tool", id = "call", arguments = "{\"a\":1}", index = 0 }];
        draft.Images = [MessageImage.FromBase64("QUJD", "image/png")];

        MessageEditDraftValidator.Validate(draft, chat, message).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_RejectsEmptySender(string sender)
    {
        var draft = MessageEditDraft.FromMessage(NewMessage());
        draft.Sender = sender;

        MessageEditDraftValidator.Validate(draft).Should().Contain("sender");
    }

    [Fact]
    public void Validate_RejectsMissingToolCallNameAndId()
    {
        var draft = MessageEditDraft.FromMessage(NewMessage());
        draft.ToolCalls = [new ToolCall { name = "", id = "", arguments = "{}", index = 0 }];

        var error = MessageEditDraftValidator.Validate(draft);

        error.Should().NotBeNull();
        error.Should().Contain("name");
    }

    [Fact]
    public void Validate_RejectsInvalidToolArguments()
    {
        var draft = MessageEditDraft.FromMessage(NewMessage());
        draft.ToolCalls = [new ToolCall { name = "tool", id = "call", arguments = "{broken", index = 0 }];

        MessageEditDraftValidator.Validate(draft).Should().Contain("arguments");
    }

    [Fact]
    public void Validate_RejectsImageWithoutData()
    {
        var draft = MessageEditDraft.FromMessage(NewMessage());
        draft.Images = [new MessageImage { MimeType = "image/png" }];

        MessageEditDraftValidator.Validate(draft).Should().Contain("images[0]");
    }

    [Fact]
    public void Validate_RejectsEmptyIdForInPlaceEdit()
    {
        var chat = new Chat { Name = "test" };
        var message = NewMessage();
        chat.AddMessage(message);
        var draft = MessageEditDraft.FromMessage(message);
        draft.Id = Guid.Empty;

        MessageEditDraftValidator.Validate(draft, chat, message, saveAsNewBranch: false).Should().Contain("Id");
    }

    [Fact]
    public void Validate_RejectsDuplicateIdForInPlaceEditButAllowsNewBranch()
    {
        var chat = new Chat { Name = "test" };
        var first = NewMessage(content: "first");
        var second = NewMessage(content: "second");
        chat.AddMessage(first);
        chat.AddMessage(second);
        var draft = MessageEditDraft.FromMessage(second);
        draft.Id = first.Id;

        MessageEditDraftValidator.Validate(draft, chat, second, saveAsNewBranch: false)
            .Should().Contain("already exists");
        MessageEditDraftValidator.Validate(draft, chat, second, saveAsNewBranch: true)
            .Should().BeNull();
    }

    [Fact]
    public void Validate_RejectsNullDraft()
    {
        MessageEditDraftValidator.Validate(null).Should().NotBeNull();
    }
}
