using System.Globalization;

namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Where overviews live on disk, and how those directories are shaped. Two callers need it: the
/// writer (which must work whether or not a container ever started) and the sandbox (which mounts
/// the same directories, as a different, non-root user).
/// </summary>
public static class SessionOverviewDirectory
{
    /// <summary>Writable by the model for its own files; the overviews live one level down.</summary>
    public const string HiddenDirectoryName = ".dotto";

    public const string SessionsDirectoryName = "sessions";

    public const UnixFileMode HiddenDirectoryMode =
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
        Path.Combine(callerStorageDir, HiddenDirectoryName, SessionsDirectoryName);

    public static string SessionsPath(string storageBasePath, ulong callerId) =>
        SessionsPath(Path.Combine(storageBasePath, callerId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Creates both directories, idempotently, with the modes the sandbox needs.</summary>
    public static void Ensure(string callerStorageDir)
    {
        var sessions = SessionsPath(callerStorageDir);
        Directory.CreateDirectory(sessions);

        if (OperatingSystem.IsWindows())
            return;

        File.SetUnixFileMode(Path.GetDirectoryName(sessions)!, HiddenDirectoryMode);
        File.SetUnixFileMode(sessions, SessionsDirectoryMode);
    }
}
