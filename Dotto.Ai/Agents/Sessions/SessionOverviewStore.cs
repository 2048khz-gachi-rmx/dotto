using System.Globalization;

namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Where the overviews live and what their directories look like. One place, because the bot
/// creates them (before the sandbox exists) and the sandbox mounts them: the two must agree on
/// names and modes, and the sandbox runs as a different, non-root user.
/// </summary>
public static class SessionOverviewStore
{
    /// <summary>Writable for the model's own files, beside the read-only store.</summary>
    public const string DirectoryName = ".dotto";

    public const string SessionsDirectoryName = "sessions";

    public const UnixFileMode DirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    public const UnixFileMode SessionsDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public const UnixFileMode OverviewFileMode =
        UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>The overview directory inside one caller's storage.</summary>
    public static string SessionsPath(string callerStorageDir) =>
        Path.Combine(callerStorageDir, DirectoryName, SessionsDirectoryName);

    public static string SessionsPath(string storageBasePath, ulong callerId) =>
        SessionsPath(Path.Combine(storageBasePath, callerId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Creates both directories, idempotently, with the modes the sandbox needs.</summary>
    public static void Ensure(string callerStorageDir)
    {
        var sessions = SessionsPath(callerStorageDir);
        Directory.CreateDirectory(sessions);

        if (OperatingSystem.IsWindows())
            return;

        File.SetUnixFileMode(Path.GetDirectoryName(sessions)!, DirectoryMode);
        File.SetUnixFileMode(sessions, SessionsDirectoryMode);
    }
}
