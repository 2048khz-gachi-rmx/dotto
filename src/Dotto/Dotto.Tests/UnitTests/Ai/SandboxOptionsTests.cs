using Dotto.Ai;
using Dotto.Ai.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>Configuration-binding behavior for <see cref="SandboxOptions"/>.</summary>
public class SandboxOptionsTests
{
    private static SandboxOptions Resolve(params (string Key, string Value)[] values)
    {
        var config = new Dictionary<string, string?>();
        foreach (var (key, value) in values)
            config[$"Ai:Sandbox:{key}"] = value;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(config)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddAi(_ => { });

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<SandboxOptions>>().Value;
    }

    [Test]
    public void DaemonUrl_DefaultsToTheSidecarService()
    {
        Resolve().DaemonUrl.ShouldBe("http://sandboxd:8080");
    }

    [Test]
    public void DaemonUrl_CanBeOverridden()
    {
        Resolve(("DaemonUrl", "http://localhost:8081")).DaemonUrl.ShouldBe("http://localhost:8081");
    }

    [Test]
    public void Token_UnsetByDefault()
    {
        Resolve().Token.ShouldBeNull();
    }
}
