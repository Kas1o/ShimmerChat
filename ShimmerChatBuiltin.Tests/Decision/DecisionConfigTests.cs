using SharperLLM.Decision;
using ShimmerChatBuiltin.Decision;

namespace ShimmerChatBuiltin.Tests.Decision;

public class DecisionConfigTests
{
    [Fact]
    public void Store_RoundTripsConfigurations()
    {
        var kv = new InMemoryKvData();
        var configs = new List<DecisionApiConfig>
        {
            new()
            {
                Name = "local route",
                Protocol = DecisionApiProtocol.SystemOne,
                Endpoint = "http://localhost:8000/v1/systemone",
                ApiKey = "",
                Model = "Qwen/Qwen3-0.6B",
                Pinned = true
            }
        };

        DecisionApiConfigStore.Save(kv, configs);
        var (loaded, error) = DecisionApiConfigStore.Load(kv);

        error.Should().BeNull();
        loaded.Should().ContainSingle();
        loaded[0].Id.Should().Be(configs[0].Id);
        loaded[0].Name.Should().Be("local route");
        loaded[0].Protocol.Should().Be(DecisionApiProtocol.SystemOne);
        loaded[0].Endpoint.Should().Be("http://localhost:8000/v1/systemone");
        loaded[0].Pinned.Should().BeTrue();
    }

    [Fact]
    public void Store_BrokenJson_ReturnsErrorInsteadOfEmptySuccess()
    {
        var kv = new InMemoryKvData();
        kv.Write("DecisionApiSettings", "configs", "{ not a list");

        var (loaded, error) = DecisionApiConfigStore.Load(kv);

        loaded.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Validate_RejectsRelativeEndpoint()
    {
        var config = new DecisionApiConfig
        {
            Endpoint = "/v1/decisions",
            Model = "gpt-6-luna"
        };

        DecisionApiConfigStore.Validate(config).Should().NotBeNull();
    }

    [Theory]
    [InlineData(DecisionApiProtocol.OpenAIDecisions, typeof(OpenAIDecisionsClient))]
    [InlineData(DecisionApiProtocol.SystemOne, typeof(SystemOneDecisionsClient))]
    public void CreateSetting_SelectsClientForProtocol(
        DecisionApiProtocol protocol,
        Type expectedClientType)
    {
        var config = new DecisionApiConfig
        {
            Name = "test",
            Protocol = protocol,
            Endpoint = protocol == DecisionApiProtocol.OpenAIDecisions
                ? "https://example.test/v1/decisions"
                : "https://example.test/v1/systemone",
            Model = "test-model"
        };

        var setting = DecisionApiConfigStore.CreateSetting(config);

        setting.Client.Should().BeOfType(expectedClientType);
        setting.ConfigId.Should().Be(config.Id.ToString());
        setting.Model.Should().Be("test-model");
    }

    [Fact]
    public void CreateSetting_InvalidEndpoint_ThrowsExplicitly()
    {
        var config = new DecisionApiConfig
        {
            Endpoint = "not-an-absolute-url",
            Model = "model"
        };

        var act = () => DecisionApiConfigStore.CreateSetting(config);

        act.Should().Throw<ArgumentException>().WithMessage("*absolute http/https*");
    }
}
