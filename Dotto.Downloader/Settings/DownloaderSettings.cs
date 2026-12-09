namespace Dotto.Infrastructure.Downloader.Settings;

public class DownloaderSettings
{
    /// <remarks>Remote Cobalt instance; when set, Instagram URLs try it first.</remarks>
    public CobaltSettings? Cobalt { get; init; }
}
