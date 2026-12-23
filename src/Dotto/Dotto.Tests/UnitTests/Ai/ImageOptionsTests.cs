using Dotto.Ai;
using Dotto.Ai.Images;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>Configuration binding and validation for <see cref="ImageOptions"/>.</summary>
public class ImageOptionsTests
{
    private static ImageOptions Resolve(params (string Key, string Value)[] values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values
                .Select(pair => new KeyValuePair<string, string?>($"Ai:Images:{pair.Key}", pair.Value)))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddAi(_ => { });

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<ImageOptions>>().Value;
    }

    [Test]
    public void AbsentSection_UsesDefaults()
    {
        var options = Resolve();

        options.MaxBytes.ShouldBe(5 * 1024 * 1024);
        options.MaxDimension.ShouldBe(2048);
        options.MaxImagesPerInvocation.ShouldBe(4);
        options.MaxSourcePixels.ShouldBe(50_000_000);
        options.FetchTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        options.MaxRedirects.ShouldBe(3);
    }

    [Test]
    public void ConfiguredValues_AreBound()
    {
        var options = Resolve(("MaxBytes", "1048576"), ("MaxDimension", "512"), ("MaxRedirects", "0"));

        options.MaxBytes.ShouldBe(1024 * 1024);
        options.MaxDimension.ShouldBe(512);
        options.MaxRedirects.ShouldBe(0);
    }

    [TestCase("MaxImagesPerInvocation", "0")]
    [TestCase("MaxDimension", "1")]
    [TestCase("MaxBytes", "1")]
    [TestCase("FetchTimeout", "00:00:00")]
    public void InvalidValues_FailStartupValidation(string key, string value)
    {
        Should.Throw<OptionsValidationException>(() => Resolve((key, value)));
    }
}
