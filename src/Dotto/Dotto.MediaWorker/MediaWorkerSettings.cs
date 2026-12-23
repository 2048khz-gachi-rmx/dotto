using System.ComponentModel.DataAnnotations;

namespace Dotto.MediaWorker;

/// <summary>
/// Connection to the out-of-process media worker. The bot never falls back to
/// running yt-dlp/ffmpeg locally.
/// </summary>
public class MediaWorkerSettings
{
    /// <remarks>Absolute http(s) base URL, e.g. <c>http://media-worker:8080</c>.</remarks>
    [Required(AllowEmptyStrings = false)]
    public string BaseUrl { get; set; } = "";

    [Range(typeof(TimeSpan), "00:00:05", "01:00:00")]
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Maximum idle time between reads of a streamed download/compression body.
    /// A worker that sends headers and then stalls fails instead of hanging the
    /// Discord upload indefinitely.
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:05", "01:00:00")]
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromMinutes(2);
}
