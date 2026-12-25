using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dotto.Ai.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Writes `<StorageBasePath>/<callerId>/.dotto/sessions/<yyyy-MM-dd-HH.mm.ss>-<id>.md` and keeps
/// the store within its byte budget.
/// <para>
/// Directories come from <see cref="SessionOverviewDirectory"/> rather than being assumed to
/// exist, because the sandbox may never have started. Writes are atomic and serialized per caller:
/// two runs for one caller finishing together must not interleave a temp file and a prune.
/// </para>
/// </summary>
public sealed class SessionOverviewWriter(
    IOptions<SandboxOptions> options,
    ILogger<SessionOverviewWriter> logger) : ISessionOverviewWriter
{
    /// <summary>Charged to every file on top of its size, so many tiny overviews still cost.</summary>
    public const long RetentionFloorBytes = 16 * 1024;

    private static readonly Regex OverviewFileName = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{2}\.[0-9]{2}\.[0-9]{2}-[0-9A-Za-z]{6}\.md$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Static: the writer is a singleton, but the gate must survive it being rebuilt per host.
    private static readonly ConcurrentDictionary<ulong, SemaphoreSlim> CallerGates = new();

    public async Task WriteAsync(SessionOverview overview, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
            return;

        var callerStorage = Path.Combine(
            settings.StorageBasePath, overview.CallerId.ToString(CultureInfo.InvariantCulture));

        var gate = CallerGates.GetOrAdd(overview.CallerId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            SessionOverviewDirectory.Ensure(callerStorage);

            var directory = SessionOverviewDirectory.SessionsPath(callerStorage);
            var path = Path.Combine(
                directory,
                overview.OverwriteExistingFile
                    ? ExistingOverviewFileName(directory, overview.SessionId) ?? FileName(overview)
                    : FileName(overview));
            var content = ClipToBytes(SessionOverviewRenderer.Render(overview), settings.SessionOverviewMaxBytes);

            await WriteAtomicallyAsync(path, content, cancellationToken);
            Prune(Path.GetDirectoryName(path)!, path, settings.SessionStoreBytes);

            logger.LogInformation(
                "Wrote session overview {SessionId} to {Path} ({Bytes} bytes)",
                overview.SessionId, path, Encoding.UTF8.GetByteCount(content));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>`yyyy-MM-dd-HH.mm.ss-xxxxxx.md`: name order is age order, in UTC like the header.</summary>
    public static string FileName(SessionOverview overview) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{overview.StartedUtc:yyyy-MM-dd-HH.mm.ss}-{overview.SessionId}.md");

    /// <summary>The existing overview filename for a session id, if one is present.</summary>
    private static string? ExistingOverviewFileName(string directory, string sessionId)
    {
        try
        {
            if (!Directory.Exists(directory))
                return null;

            var suffix = $"-{sessionId}.md";
            return Directory.EnumerateFiles(directory)
                .Select(Path.GetFileName)
                .Where(name => name is not null
                               && OverviewFileName.IsMatch(name)
                               && name.EndsWith(suffix, StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static async Task WriteAtomicallyAsync(
        string path, string content, CancellationToken cancellationToken)
    {
        var temp = Path.Combine(
            Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllTextAsync(temp, content, cancellationToken);

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, SessionOverviewDirectory.OverviewFileMode);

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    /// <summary>
    /// Deletes oldest-first until every overview fits in <paramref name="budgetBytes"/>, charging
    /// each its size plus <see cref="RetentionFloorBytes"/>. Only files matching the overview name
    /// are considered, and the file just written is never the one deleted.
    /// </summary>
    private void Prune(string directory, string justWritten, long budgetBytes)
    {
        var files = OverviewsOldestFirst(directory);
        var charges = files.ToDictionary(file => file, RetentionCharge);

        var total = charges.Values.Sum();
        foreach (var file in files)
        {
            if (total <= budgetBytes)
                return;

            if (string.Equals(file, justWritten, StringComparison.Ordinal))
                continue;

            if (TryDelete(file))
                total -= charges[file];
        }
    }

    private List<string> OverviewsOldestFirst(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(file => OverviewFileName.IsMatch(Path.GetFileName(file)))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not list session overviews in {Directory}", directory);
            return [];
        }
    }

    private bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file we cannot remove still occupies the store; the next write retries.
            logger.LogWarning(ex, "Could not prune session overview {Path}", file);
            return false;
        }
    }

    private static long RetentionCharge(string file)
    {
        try
        {
            return new FileInfo(file).Length + RetentionFloorBytes;
        }
        catch (Exception)
        {
            // Unknown size: charge the floor and let the delete attempt decide.
            return RetentionFloorBytes;
        }
    }

    /// <summary>
    /// Cuts on a whole character, since the cap is a byte budget and a multi-byte character must
    /// not be split. The marker is reserved before cutting so it always fits.
    /// </summary>
    private static string ClipToBytes(string content, long maxBytes)
    {
        if (maxBytes <= 0 || Encoding.UTF8.GetByteCount(content) <= maxBytes)
            return content;

        var marker = $"\n\n[truncated: overview exceeded {maxBytes.ToString(CultureInfo.InvariantCulture)} bytes]";
        var budget = maxBytes - Encoding.UTF8.GetByteCount(marker);
        if (budget <= 0)
            return marker;

        var bytes = Encoding.UTF8.GetBytes(content);
        var length = (int)Math.Min(budget, bytes.Length);

        // A continuation byte (10xxxxxx) would split the character before it; step back to its lead.
        if (length < bytes.Length)
        {
            while (length > 0 && (bytes[length] & 0xC0) == 0x80)
                length--;
        }

        return string.Concat(Encoding.UTF8.GetString(bytes, 0, length).TrimEnd(), marker);
    }
}
