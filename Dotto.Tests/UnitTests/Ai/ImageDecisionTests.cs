using Dotto.Ai.Images;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins the pass-through decision: what is sent untouched, what the worker has to fix, and what
/// is refused before anything decodes it.
/// </summary>
public class ImageDecisionTests
{
    private static readonly ImageOptions Options = new()
    {
        MaxBytes = 5 * 1024 * 1024,
        MaxDimension = 2048,
        MaxSourcePixels = 50_000_000
    };

    private static ImageInfo Still(int width, int height) =>
        new(ImageFormat.Png, width, height, Animated: false, FrameCount: 1);

    [Test]
    public void WithinLimits_IsPassedThrough() =>
        ImageDecision.Decide(Still(1920, 1080), 1024, Options).ShouldBe(ImageAction.PassThrough);

    [Test]
    public void LongEdgeAtTheLimit_IsPassedThrough() =>
        ImageDecision.Decide(Still(2048, 1024), 1024, Options).ShouldBe(ImageAction.PassThrough);

    [Test]
    public void OversizedDimension_IsNormalized() =>
        ImageDecision.Decide(Still(4096, 2160), 1024, Options).ShouldBe(ImageAction.Normalize);

    [Test]
    public void Animated_IsAlwaysNormalized_EvenWhenSmall() =>
        ImageDecision.Decide(new ImageInfo(ImageFormat.Gif, 64, 64, true, 4), 2048, Options)
            .ShouldBe(ImageAction.Normalize);

    [Test]
    public void OversizedBytes_AreRejected()
    {
        Should.Throw<ImageFormatException>(
                () => ImageDecision.Decide(Still(100, 100), Options.MaxBytes + 1, Options))
            .Message.ShouldContain("byte limit");
    }

    [Test]
    public void OversizedPixelCount_IsRejectedBeforeAnyOtherCheck()
    {
        var info = new ImageInfo(ImageFormat.WebP, 100_000, 100_000, false, 1);

        Should.Throw<ImageFormatException>(() => ImageDecision.Decide(info, 10, Options))
            .Message.ShouldContain("pixel limit");
    }

    [Test]
    public void ZeroPixels_AreRejected() =>
        Should.Throw<ImageFormatException>(
            () => ImageDecision.Decide(new ImageInfo(ImageFormat.Jpeg, 0, 0, false, 1), 10, Options));
}
