using Dotto.Ai.Agents.Sessions;
using System.Runtime.Versioning;
using Dotto.Ai.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Filesystem behaviour of the overview store: naming, creation when the sandbox never started,
/// the per-file cap, retention and its exclusions.
/// </summary>
public class SessionOverviewWriterTests
{
    private const ulong CallerId = 42;

    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Path.Combine(
        Path.GetTempPath(), "dotto-overviews-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private SessionOverviewWriter CreateWriter(Action<SandboxOptions>? configure = null)
    {
        var options = new SandboxOptions { StorageBasePath = _root, Enabled = true };
        configure?.Invoke(options);

        return new SessionOverviewWriter(
            Options.Create(options), NullLogger<SessionOverviewWriter>.Instance);
    }

    private string StoreDirectory => SessionOverviewDirectory.SessionsPath(_root, CallerId);

    private static SessionOverview CreateOverview(
        string sessionId = "ahs72k",
        DateTime? started = null,
        string answer = "The answer.",
        Action<SessionOverview>? configure = null)
    {
        var overview = new SessionOverview
        {
            SessionId = sessionId,
            CallerId = CallerId,
            CallerName = "tester",
            ChannelId = 7,
            GuildId = 9,
            StartedUtc = started ?? new DateTime(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc),
            Turns = 1,
            Prompt = "do the thing",
            Answer = answer
        };

        configure?.Invoke(overview);
        return overview;
    }

    [Test]
    public async Task Write_CreatesTheStoreEvenWithoutASandbox()
    {
        Directory.Exists(StoreDirectory).ShouldBeFalse();

        await CreateWriter().WriteAsync(CreateOverview(), CancellationToken.None);

        Directory.Exists(StoreDirectory).ShouldBeTrue();
        File.Exists(Path.Combine(StoreDirectory, "2026-11-14-22.30.56-ahs72k.md")).ShouldBeTrue();
    }

    [Test]
    public async Task Write_UsesTheDateThenIdName()
    {
        await CreateWriter().WriteAsync(CreateOverview(), CancellationToken.None);

        var file = Directory.EnumerateFiles(StoreDirectory).ShouldHaveSingleItem();
        Path.GetFileName(file).ShouldBe("2026-11-14-22.30.56-ahs72k.md");
    }

    [Test]
    public async Task Write_LeavesNoTemporaryFileBehind()
    {
        await CreateWriter().WriteAsync(CreateOverview(), CancellationToken.None);

        Directory.EnumerateFiles(StoreDirectory)
            .Select(Path.GetFileName)
            .ShouldAllBe(name => name!.EndsWith(".md", StringComparison.Ordinal));
    }

    [Test]
    public async Task Write_TruncatesAtThePerFileCap()
    {
        var writer = CreateWriter(options => options.SessionOverviewMaxBytes = 16 * 1024);

        await writer.WriteAsync(
            CreateOverview(answer: new string('x', 64 * 1024)), CancellationToken.None);

        var content = await File.ReadAllTextAsync(
            Path.Combine(StoreDirectory, "2026-11-14-22.30.56-ahs72k.md"));

        content.Length.ShouldBeLessThanOrEqualTo(16 * 1024);
        content.ShouldContain("[truncated: overview exceeded");
        // The caveat sits in the header precisely so truncation cannot remove it.
        content.ShouldContain("full conversation is not stored in this file");
    }

    [Test]
    public async Task Write_PrunesOldestFirstAndKeepsTheFreshOne()
    {
        var writer = CreateWriter(options =>
        {
            options.SessionStoreBytes = 40 * 1024;
            // Each file charges 16 KiB, so two fit and the third evicts the oldest.
            options.SessionOverviewMaxBytes = 16 * 1024;
        });

        await writer.WriteAsync(CreateOverview("aaaaaa", started: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)), CancellationToken.None);
        await writer.WriteAsync(CreateOverview("bbbbbb", started: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)), CancellationToken.None);
        await writer.WriteAsync(CreateOverview("cccccc", started: new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc)), CancellationToken.None);

        var names = Directory.EnumerateFiles(StoreDirectory)
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        names.Count.ShouldBe(2);
        names.ShouldNotContain("2026-01-01-00.00.00-aaaaaa.md");
        names.ShouldContain("2026-01-03-00.00.00-cccccc.md");
    }

    [Test]
    public async Task Write_KeepsAFreshFileThatAloneExceedsTheBudget()
    {
        var writer = CreateWriter(options =>
        {
            options.SessionStoreBytes = 64 * 1024;
            options.SessionOverviewMaxBytes = 256 * 1024;
        });

        await writer.WriteAsync(CreateOverview("aaaaaa", started: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)), CancellationToken.None);
        await writer.WriteAsync(
            CreateOverview("bbbbbb", started: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), answer: new string('x', 128 * 1024)),
            CancellationToken.None);

        Directory.EnumerateFiles(StoreDirectory)
            .Select(Path.GetFileName)
            .ShouldBe(new[] { "2026-01-02-00.00.00-bbbbbb.md" });
    }

    [Test]
    public async Task Write_IgnoresFilesThatAreNotOverviews()
    {
        var writer = CreateWriter(options => options.SessionStoreBytes = 64 * 1024);
        Directory.CreateDirectory(StoreDirectory);
        var stray = Path.Combine(StoreDirectory, "notes.md");
        await File.WriteAllTextAsync(stray, new string('x', 128 * 1024));

        await writer.WriteAsync(CreateOverview(), CancellationToken.None);

        File.Exists(stray).ShouldBeTrue();
    }


    [Test]
    public async Task Write_SameAuthorContinuationOverwritesTheOriginalOverviewFile()
    {
        var writer = CreateWriter();
        await writer.WriteAsync(
            CreateOverview("ahs72k", started: new DateTime(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc),
                answer: "first answer"),
            CancellationToken.None);

        await writer.WriteAsync(
            CreateOverview("ahs72k", started: new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                answer: "second answer",
                configure: overview => overview.OverwriteExistingFile = true),
            CancellationToken.None);

        var files = Directory.EnumerateFiles(StoreDirectory).ToList();
        files.ShouldHaveSingleItem();
        Path.GetFileName(files[0]).ShouldBe("2026-11-14-22.30.56-ahs72k.md");
        var content = await File.ReadAllTextAsync(files[0]);
        content.ShouldContain("second answer");
        content.ShouldNotContain("first answer");
        content.ShouldContain("Started: 2026-12-01 10:00:00 UTC");
    }

    [Test]
    public async Task Write_SameAuthorContinuationFallsBackToNewFilenameWhenNoExistingFile()
    {
        var writer = CreateWriter();
        await writer.WriteAsync(
            CreateOverview("ahs72k", started: new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                configure: overview => overview.OverwriteExistingFile = true),
            CancellationToken.None);

        Directory.EnumerateFiles(StoreDirectory)
            .Select(Path.GetFileName)
            .ShouldBe(new[] { "2026-12-01-10.00.00-ahs72k.md" });
    }

    [Test]
    public async Task Write_CrossUserContinuationIsIsolatedAndRecordsItsSource()
    {
        var writer = CreateWriter();
        var original = CreateOverview("abc123",
            started: new DateTime(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc), answer: "alice answer");
        await writer.WriteAsync(original, CancellationToken.None);

        var bob = new SessionOverview
        {
            SessionId = "xyz789",
            CallerId = 99,
            CallerName = "bob",
            ChannelId = 7,
            GuildId = 9,
            StartedUtc = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            Turns = 1,
            Prompt = "bob question",
            Answer = "bob answer",
            SourceSessionId = "42-abc123"
        };
        await writer.WriteAsync(bob, CancellationToken.None);

        var aliceFiles = Directory.EnumerateFiles(StoreDirectory).ToList();
        aliceFiles.ShouldHaveSingleItem();
        var aliceContent = await File.ReadAllTextAsync(aliceFiles[0]);
        aliceContent.ShouldContain("alice answer");
        aliceContent.ShouldNotContain("bob answer");

        var bobDir = SessionOverviewDirectory.SessionsPath(_root, 99);
        var bobFiles = Directory.EnumerateFiles(bobDir).ToList();
        bobFiles.ShouldHaveSingleItem();
        Path.GetFileName(bobFiles[0]).ShouldBe("2026-12-01-10.00.00-xyz789.md");
        var bobContent = await File.ReadAllTextAsync(bobFiles[0]);
        bobContent.ShouldContain("bob answer");
        bobContent.ShouldContain("Source session: 42-abc123");
    }

    [Test]
    public async Task Write_DoesNothingWhenTheSandboxIsDisabled()
    {
        var writer = CreateWriter(options => options.Enabled = false);

        await writer.WriteAsync(CreateOverview(), CancellationToken.None);

        Directory.Exists(_root).ShouldBeFalse();
    }

    [Test]
    public async Task Write_IsIdempotentForTheSameSession()
    {
        var writer = CreateWriter();

        await writer.WriteAsync(CreateOverview(answer: "first"), CancellationToken.None);
        await writer.WriteAsync(CreateOverview(answer: "second"), CancellationToken.None);

        var content = await File.ReadAllTextAsync(
            Path.Combine(StoreDirectory, "2026-11-14-22.30.56-ahs72k.md"));

        content.ShouldContain("second");
        Directory.EnumerateFiles(StoreDirectory).Count().ShouldBe(1);
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task Write_SetsTheStoreModesExpectedByTheSandboxUser()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Unix file modes only.");

        await CreateWriter().WriteAsync(CreateOverview(), CancellationToken.None);

        var store = Path.GetDirectoryName(StoreDirectory)!;

        File.GetUnixFileMode(store).ShouldBe(SessionOverviewDirectory.HiddenDirectoryMode);
        File.GetUnixFileMode(StoreDirectory).ShouldBe(SessionOverviewDirectory.SessionsDirectoryMode);
    }
}
