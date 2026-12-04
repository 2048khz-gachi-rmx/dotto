using Dotto.Infrastructure.Downloader.Contracts.Models;
using Dotto.Infrastructure.Downloader.Contracts.Models.Metadata;
using Shouldly;

namespace Dotto.Tests.UnitTests.Services;

/// <summary>
/// A file is named by what it is, not by what was asked for: the picker chooses formats and the
/// downloader merges them into a container of its own choosing.
/// </summary>
public class DownloadedMediaNamingTests
{
    [Test]
    public void TheProducedExtensionWinsOverThePickedFormat()
    {
        var media = Media("clip", videoExtension: "mp4", produced: ".webm");

        media.GetFileName().ShouldBe("clip.webm");
    }

    [Test]
    public void ThePickedFormatIsUsedWhenTheDownloaderReportsNothing()
    {
        var media = Media("clip", videoExtension: "webm");

        media.GetFileName().ShouldBe("clip.webm");
    }

    [Test]
    public void TheReceivedFilenameIsUsedWhenNoFormatWasPicked()
    {
        var media = new DownloadedMedia
        {
            Video = new MemoryStream(),
            FileSize = 0,
            Number = 1,
            Metadata = new DownloadedMediaMetadata { Title = "clip", Extension = ".webm" },
            VideoFormat = null,
            AudioFormat = null
        };

        media.GetFileName().ShouldBe("clip.webm");
    }

    private static DownloadedMedia Media(string title, string? videoExtension, string? produced = null) => new()
    {
        Video = new MemoryStream(),
        FileSize = 0,
        Number = 1,
        Metadata = new DownloadedMediaMetadata { Title = title },
        VideoFormat = new FormatData { Extension = videoExtension },
        AudioFormat = null,
        FileExtension = produced
    };
}
