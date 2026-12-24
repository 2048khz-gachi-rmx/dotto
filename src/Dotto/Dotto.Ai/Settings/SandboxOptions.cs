using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;

namespace Dotto.Ai.Settings;

public class SandboxOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Base URL of the sandboxd sidecar, the only process allowed to talk to the
    /// Docker daemon. The bot has no Docker client of its own.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string DaemonUrl { get; set; } = "http://sandboxd:8080";

    /// <summary>Optional shared secret sent as X-Sandboxd-Token; unset means rely on the private network.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// Host directory per caller, bind-mounted as /storage. sandboxd is configured
    /// with the same root so it can enforce the storage quota.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string StorageBasePath { get; set; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        ? Path.Combine(Path.GetTempPath(), "dotto-sandbox-storage")
        : "/var/lib/dotto-sandbox";

    /// <summary>
    /// Byte budget for the caller's session overviews, charged as file size plus 16 KiB per file.
    /// Oldest overviews are deleted after each write until the store fits.
    /// </summary>
    [Range(64 * 1024, 64 * 1024 * 1024)]
    public long SessionStoreBytes { get; set; } = 1024 * 1024;

    /// <summary>Hard cap on a single overview file; a longer render is truncated with a marker.</summary>
    [Range(16 * 1024, 4 * 1024 * 1024)]
    public long SessionOverviewMaxBytes { get; set; } = 256 * 1024;

    /// <summary>How long the bot waits for sandboxd to create and start a container.</summary>
    [Range(typeof(TimeSpan), "00:00:05", "00:05:00")]
    public TimeSpan ContainerStartTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
