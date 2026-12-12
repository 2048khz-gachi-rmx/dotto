using Dotto.Ai.Settings;
using Dotto.Common.Configuration;
using Dotto.Application.Configuration;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpSettingsTests
{
    [Test]
    public void Defaults_AreRegistered()
    {
        var settings = new McpSettings();

        settings.Enabled.ShouldBeTrue();
        settings.UserServersEnabled.ShouldBeTrue();
        settings.MaxPromptChars.ShouldBe(50_000);
        settings.MaxToolResultChars.ShouldBe(20_000);
        settings.MaxResponseBytes.ShouldBe(8_388_608);
        settings.MaxDiscoveryBytes.ShouldBe(16_777_216);
        settings.DiscoveryTimeout.ShouldBe(TimeSpan.FromSeconds(20));
        settings.ToolTimeout.ShouldBe(TimeSpan.FromSeconds(60));
        settings.Servers.ShouldBeEmpty();
    }

    [Test]
    public void FindServer_IsCaseInsensitive()
    {
        var settings = new McpSettings
        {
            Servers = { ["GitHub"] = new McpServerSettings { Url = new Uri("https://example.com/mcp") } }
        };

        settings.FindServer("github").ShouldNotBeNull();
        settings.FindServer("GITHUB").ShouldNotBeNull();
        settings.FindServer("missing").ShouldBeNull();
    }

    [Test]
    public void ResourceGuards_AreGlobalOnly_AndServerDefinitionsAreScoped()
    {
        var registry = new ConfigurationSchemaRegistry(
            [new ConfigurationOptionSchema("Ai", typeof(AiSettings))]);

        registry.GetScopeSupport("Ai:Mcp:MaxResponseBytes").ShouldBe(ConfigurationScopeSupport.Global);
        registry.GetScopeSupport("Ai:Mcp:MaxDiscoveryBytes").ShouldBe(ConfigurationScopeSupport.Global);
        registry.GetScopeSupport("Ai:Mcp:DiscoveryTimeout").ShouldBe(ConfigurationScopeSupport.Global);
        registry.GetScopeSupport("Ai:Mcp:ToolTimeout").ShouldBe(ConfigurationScopeSupport.Global);
        registry.GetScopeSupport("Ai:Mcp:MaxPromptChars").ShouldBe(ConfigurationScopeSupport.Any);
        registry.GetScopeSupport("Ai:Mcp:Servers:github:Url").ShouldBe(ConfigurationScopeSupport.Any);
    }

    [Test]
    public void Validator_RejectsInvalidNestedValues()
    {
        var settings = new AiSettings
        {
            BaseUrl = new Uri("https://example.com"),
            ApiKey = "key",
            AssistantModel = "model",
            ChatAssistant = new ChatAssistantSettings { MaxTurns = 0 },
            Mcp = new McpSettings
            {
                MaxResponseBytes = 100,
                Servers =
                {
                    ["github"] = new McpServerSettings { Url = null }
                }
            }
        };

        var result = new AiSettingsValidator().Validate(null, settings);

        result.Failed.ShouldBeTrue();
        result.Failures.ShouldContain(message => message.Contains("MaxTurns"));
        result.Failures.ShouldContain(message => message.Contains("MaxResponseBytes"));
        result.Failures.ShouldContain(message => message.Contains("github"));
    }

    [Test]
    public void Validator_AcceptsTheDefaults()
    {
        var settings = new AiSettings
        {
            BaseUrl = new Uri("https://example.com"),
            ApiKey = "key",
            AssistantModel = "model",
            ChatAssistant = new ChatAssistantSettings()
        };

        var result = new AiSettingsValidator().Validate(null, settings);

        result.Succeeded.ShouldBeTrue();
    }
}
