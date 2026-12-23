using Dotto.Ai.Settings;
using Dotto.Application.Configuration;
using Dotto.Common.Configuration;
using Dotto.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Dotto.Tests.UnitTests.Configuration;

public class McpConfigurationTests
{
    private static ConfigurationValueValidator Build() => new(
        new ConfigurationSchemaRegistry([new ConfigurationOptionSchema("Ai", typeof(AiSettings))]));

    private static IConfiguration Base() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:BaseUrl"] = "https://example.com/v1",
            ["Ai:ApiKey"] = "key",
            ["Ai:AssistantModel"] = "model",
            ["Ai:Mcp:Servers:github:Url"] = "https://example.com/mcp"
        })
        .Build();

    [Test]
    public void DictionaryLeaf_IsWritableAtGlobalAndScopedLevels()
    {
        Build().Validate("Ai:Mcp:Servers:jira:Url", "https://jira.example/mcp",
                ConfigurationScope.Global, Base())
            .IsValid.ShouldBeTrue();

        Build().Validate("Ai:Mcp:Servers:jira:Url", "https://jira.example/mcp",
                ConfigurationScope.Guild, Base())
            .IsValid.ShouldBeTrue();
    }

    [Test]
    public void ResourceGuards_RejectAScopedOverride()
    {
        var result = Build().Validate("Ai:Mcp:MaxResponseBytes", "1048576",
            ConfigurationScope.Guild, Base());

        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("startup");
    }

    [Test]
    public void InvalidBoolean_IsRejected()
    {
        var result = Build().Validate("Ai:Mcp:Servers:github:Enabled", "maybe",
            ConfigurationScope.Global, Base());

        result.IsValid.ShouldBeFalse();
    }

    [Test]
    public void ApiKey_IsMaskedByTheSecretRule()
    {
        ConfigurationSecretMask.MaskIfSecret("Ai:Mcp:Servers:github:ApiKey", "secret")
            .ShouldBe("***");
        ConfigurationSecretMask.MaskIfSecret("Ai:Mcp:Servers:github:Url", "https://example.com/mcp")
            .ShouldBe("https://example.com/mcp");
    }
}
