using ShimmerChatBuiltin.Providers;

namespace ShimmerChatBuiltin.Tests.Providers;

/// <summary>
/// CRON 触发消息完全由内置提供器构造：数量、内容与发送角色都不在框架契约里。
/// </summary>
public class CronProviderTriggerMessagesTests
{
    [Fact]
    public void DefaultSendRole_WritesSingleSystemMessage()
    {
        var provider = new CronProvider { TriggerText = "morning" };

        var messages = provider.CreateManualTriggerMessages();

        messages.Should().ContainSingle();
        messages[0].sender.Should().Be(Sender.System);
        messages[0].CurrentVersion!.Content.Should().Be("morning");
    }

    [Theory]
    [InlineData(CronTriggerSender.User, Sender.User)]
    [InlineData(CronTriggerSender.Assistant, Sender.AI)]
    [InlineData(CronTriggerSender.System, Sender.System)]
    public void SendRole_IsMappedToMessageSender(CronTriggerSender role, string expectedSender)
    {
        var provider = new CronProvider { TriggerText = "hello", SendRole = role };

        var messages = provider.CreateManualTriggerMessages();

        messages.Should().ContainSingle();
        messages[0].sender.Should().Be(expectedSender);
    }

    [Fact]
    public void EmptyTriggerText_ProducesNoInitialMessages()
    {
        var provider = new CronProvider { TriggerText = "   " };

        provider.CreateManualTriggerMessages().Should().BeEmpty();
    }

    [Fact]
    public void OldConfigWithoutSendRole_KeepsSystemDefault()
    {
        // 旧事件的 ConfigJson 没有 SendRole 键，升级后行为必须保持 System。
        var provider = new CronProvider();
        ProviderConfigHelper.Populate(provider,
            """{"CronExpression":"0 9 * * *","TriggerText":"morning"}""");

        var messages = provider.CreateManualTriggerMessages();

        messages.Should().ContainSingle();
        messages[0].sender.Should().Be(Sender.System);
    }

    [Fact]
    public void ConfigRoundTrip_PreservesSendRole()
    {
        var source = new CronProvider
        {
            CronExpression = "0 9 * * *",
            TriggerText = "morning",
            SendRole = CronTriggerSender.Assistant
        };

        var target = new CronProvider();
        ProviderConfigHelper.Populate(target, ProviderConfigHelper.Serialize(source));

        target.CreateManualTriggerMessages().Should().ContainSingle()
            .Which.sender.Should().Be(Sender.AI);
    }

    [Fact]
    public void OutOfRangeSendRoleInConfig_FailsExplicitly()
    {
        var provider = new CronProvider { TriggerText = "hello" };
        ProviderConfigHelper.Populate(provider, """{"SendRole":99}""");

        var act = () => provider.CreateManualTriggerMessages();
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void CronProvider_SupportsManualTrigger()
    {
        var provider = new CronProvider();

        (provider is IManualTriggerProvider).Should().BeTrue();
    }
}
