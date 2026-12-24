using Dotto.Ai.Settings;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>The bot configuration points at the sandboxd sidecar; container policy lives there.</summary>
public class SandboxConfigurationTests
{
    private static SandboxOptions Bind(string environment)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(TestContext.CurrentContext.TestDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile($"appsettings.{environment}.json", optional: true)
            .Build();

        return configuration.GetSection("Ai:Sandbox").Get<SandboxOptions>()
               ?? throw new InvalidOperationException("Ai:Sandbox did not bind");
    }

    [Test]
    public void ProductionConfiguration_PointsAtSandboxdContainer()
        => Bind("Production").DaemonUrl.ShouldBe("http://sandboxd:8080");

    [Test]
    public void DevelopmentConfiguration_PointsAtLocalSandboxd()
        => Bind("Development").DaemonUrl.ShouldBe("http://localhost:8081");
}
