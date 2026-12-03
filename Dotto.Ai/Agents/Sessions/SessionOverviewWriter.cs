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
/// The directories are created through <see cref="SessionOverviewStore"/> rather than assumed to
/// exist: the writer must not depend on a container having started. Writes are atomic and
/// serialized per caller, because two runs for one caller finishing together must not interleave a
/// temp file and a prune.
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
        var directory = SessionOverviewStore.SessionsPath(callerStorage);
        var gate = CallerGates.GetOrAdd(overview.CallerId, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            SessionOverviewStore.Ensure(callerStorage);

            var fileName = FileName(overview);
            var path = Path.Combine(directory, fileName);
            var content = Clip(SessionOverviewRenderer.Render(overview), settings.SessionOverviewMaxBytes);

            await WriteAtomicallyAsync(directory, path, content, cancellationToken);
            Prune(directory, path, settings.SessionStoreBytes);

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

    private static async Task WriteAtomicallyAsync(
        string directory, string path, string content, CancellationToken cancellationToken)
    {
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, content, cancellationToken);

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, SessionOverviewStore.OverviewFileMode);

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
        try
        {
            var files = Directory.EnumerateFiles(directory)
                .Where(file => OverviewFileName.IsMatch(Path.GetFileName(file)))
                .OrderBy(file => Path.GetFileName(file), StringComparer.Ordinal)
                .ToList();

            var charged = files.ToDictionary(file => file, Charge);

            var total = charged.Values.Sum();
            foreach (var file in files)
            {
                if (total <= budgetBytes)
                    break;

                if (string.Equals(file, justWritten, StringComparison.Ordinal))
                    continue;

                try
                {
                    File.Delete(file);
                    total -= charged[file];
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file we cannot remove still occupies the store; the next write retries.
                    logger.LogWarning(ex, "Could not prune session overview {Path}", file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not prune session overviews in {Directory}", directory);
        }

        long Charge(string file)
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
    }

    private static string Clip(string content, long maxBytes)
    {
        if (maxBytes <= 0)
            return content;

        if (Encoding.UTF8.GetByteCount(content) <= maxBytes)
            return content;

        var marker = "\n\n[truncated: overview exceeded " +
                     maxBytes.ToString(CultureInfo.InvariantCulture) + " bytes]";

        var budget = maxBytes - Encoding.UTF8.GetByteCount(marker);
        if (budget <= 0)
            return marker;

        // Longest prefix that fits, found by bisection so a multi-byte character is never split.
        int low = 0, high = content.Length;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Encoding.UTF8.GetByteCount(content.AsSpan(0, middle)) <= budget)
                low = middle;
            else
                high = middle - 1;
        }

        return string.Concat(content.AsSpan(0, low).TrimEnd(), marker);
    }
}
