using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Tests.Mocks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.Ai;

/// <summary>
/// Integration tests for the sandbox lifecycle. These talk to a running sandboxd
/// sidecar (deploy/docker-compose.yml publishes it on 127.0.0.1:8081) and require
/// the dotto-sandbox:latest image to be built.
///
/// Marked [Explicit] so they don't run in CI — run manually with:
///   dotnet test --filter "FullyQualifiedName~SandboxIntegrationTests"
/// </summary>
[Explicit]
[Category("Integration")]
[Parallelizable(ParallelScope.Children)]
public class SandboxIntegrationTests
{
    private const string SandboxImage = "dotto-sandbox:latest";
    private const string DaemonUrl = "http://127.0.0.1:8081";
    private static bool IsRuntimeAvailable()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            return http.GetAsync(DaemonUrl + "/healthz").GetAwaiter().GetResult().IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static Sandbox CreateSandbox(SandboxOptions? options = null)
    {
        var opts = options ?? new SandboxOptions
        {
            DaemonUrl = DaemonUrl,
            ContainerStartTimeout = TimeSpan.FromSeconds(60),
            StorageBasePath = Path.Combine(Path.GetTempPath(), "dotto-sandbox-it-" + Guid.NewGuid().ToString("N")),
        };
        var daemon = SandboxDaemonClient.Create(opts.DaemonUrl, opts.Token);
        return new Sandbox(Options.Create(opts), NullLogger<Sandbox>.Instance, daemon);
    }

    private static void DeleteStorageBase(string? storageDir)
    {
        if (string.IsNullOrEmpty(storageDir))
            return;

        var baseDir = Path.GetDirectoryName(storageDir);
        try
        {
            if (baseDir != null && Directory.Exists(baseDir))
                Directory.Delete(baseDir, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Test]
    public async Task InitializeAsync_CreatesPersistentStorageDirectory()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        // Arrange
        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];
        const ulong callerId = 1234;

        try
        {
            // Act
            var meta = await sandbox.InitializeAsync(sessionId, callerId, CancellationToken.None);

            // Assert
            meta.SessionId.ShouldBe(sessionId);
            meta.CallerId.ShouldBe(callerId);
            Directory.Exists(meta.HostStorageDir).ShouldBeTrue();
            meta.HostStorageDir.ShouldEndWith(callerId.ToString());
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task EnsureStartedAsync_CreatesAndStartsContainer()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);

            // Act
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Assert
            container.ContainerId.ShouldNotBeNullOrEmpty();

            // The container should accept a command
            var result = await container.ExecuteAsync("echo ready", "/work", "", CancellationToken.None);
            result.Stdout.ShouldContain("ready");
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task EnsureStartedAsync_SecondCallReusesSameContainer()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);

            var first = await sandbox.EnsureStartedAsync(CancellationToken.None);
            var second = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Assert — same container instance reused
            second.ContainerId.ShouldBe(first.ContainerId);
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task ExecuteAsync_RunsCommandAndReturnsOutput()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Act
            var result = await container.ExecuteAsync("echo hello", "/work", "", CancellationToken.None);

            // Assert
            result.ExitCode.ShouldBe(0);
            result.Stdout.ShouldContain("hello");
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task ExecuteAsync_ChartingLibrariesAreInstalled()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Act: render a plot and draw text with Pillow, the two things an assistant reaches
            // for when asked to "draw a chart" or "annotate an image".
            const string script = """
                python3 - <<'PY'
                import matplotlib
                matplotlib.use("Agg")
                import matplotlib.pyplot as plt
                from PIL import Image, ImageDraw, ImageFont

                fig, ax = plt.subplots(figsize=(4, 2), dpi=90)
                ax.plot([1, 2, 3], [2, 1, 3])
                fig.savefig("/work/plot.png")
                plt.close(fig)

                font = ImageFont.truetype(
                    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", 16)
                image = Image.new("RGB", (120, 40), "white")
                ImageDraw.Draw(image).text((4, 4), "hi", fill="black", font=font)
                image.save("/work/text.png")
                print("rendered")
                PY
                """;

            var result = await container.ExecuteAsync(script, "/work", "", CancellationToken.None);

            // Assert
            result.ExitCode.ShouldBe(0);
            result.Stdout.ShouldContain("rendered");

            var sizes = await container.ExecuteAsync(
                "stat -c %s /work/plot.png /work/text.png", "/work", "", CancellationToken.None);
            sizes.ExitCode.ShouldBe(0);
            sizes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(long.Parse).ShouldAllBe(size => size > 200);
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task ExecuteAsync_DetachedGrandchildDoesNotHangSession()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // The background child inherits the shell's stdout/stderr pipes and
            // outlives the shell; the server must return after its bounded
            // drain instead of waiting for the pipe to close.
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var result = await container.ExecuteAsync(
                "sh -c 'sleep 30' & echo started", "/work", "", CancellationToken.None);
            stopwatch.Stop();

            result.ExitCode.ShouldBe(0);
            result.Stdout.ShouldContain("started");
            stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task ExecuteAsync_BinaryOutputIsSanitizedNotAnError()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Writes every byte value 0x00-0xFF: invalid UTF-8 must not fail the
            // request (previously raised UnicodeDecodeError inside communicate).
            var result = await container.ExecuteAsync(
                "python3 -c \"import sys; sys.stdout.buffer.write(bytes(range(256)))\"",
                "/work", "", CancellationToken.None);

            // Assert — sanitized text, not an error response
            result.ExitCode.ShouldBe(0);
            result.Stdout.ShouldNotBeNullOrEmpty();
            result.Stdout.ShouldContain("\uFFFD");
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task ExecuteAsync_HugeOutputReturnsBoundedResponse()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // 5 MB of output: must be drained (child never blocks) while the
            // server only retains a bounded tail.
            var result = await container.ExecuteAsync(
                "head -c 5000000 /dev/zero | tr '\\0' a",
                "/work", "", CancellationToken.None);

            // Assert
            result.ExitCode.ShouldBe(0);
            result.Stdout.Length.ShouldBeLessThanOrEqualTo(10_000);
            result.Stdout.Length.ShouldBeGreaterThan(9_000);
            result.Stdout.ShouldContain("truncated");
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task ExecuteAsync_AstralOutputStaysWithinClientBuffer()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Worst case for JSON: non-ASCII is ASCII-escaped, so each astral
            // character costs 12 bytes in the body ("\ud834\udd1e").
            var result = await container.ExecuteAsync(
                "python3 -c \"print('\\U0001D11E'*40000)\"",
                "/work", "", CancellationToken.None);

            // Assert — request succeeded and the body respects the invariant.
            // HttpClient would have thrown during buffering if it did not.
            result.ExitCode.ShouldBe(0);
            result.Stdout.ShouldContain("\U0001D11E");
            result.Stdout.ShouldContain("truncated");
            // string.Length counts UTF-16 units; the cap is on characters.
            result.Stdout.EnumerateRunes().Count().ShouldBeLessThanOrEqualTo(10_000);

            var body = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["exitCode"] = result.ExitCode,
                ["stdout"] = result.Stdout,
                ["stderr"] = result.Stderr,
            });
            var serializedBytes = Encoding.UTF8.GetByteCount(body);

            serializedBytes.ShouldBeLessThanOrEqualTo(128 * 1024);
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task FileRoundTrip_StreamsThroughSandboxApi()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            var payload = new byte[] { 1, 2, 3, 4, 5 };
            await using var source = new MemoryStream(payload);
            var path = await container.PutFileAsync("/storage/roundtrip.bin", source, payload.Length, false, CancellationToken.None);

            path.ShouldBe("/storage/roundtrip.bin");

            var file = await container.GetFileAsync(path, CancellationToken.None);
            file.Length.ShouldBe(payload.Length);

            using var sink = new MemoryStream();
            await file.Stream.CopyToAsync(sink, CancellationToken.None);
            await file.Stream.DisposeAsync();

            sink.ToArray().ShouldBe(payload);

            // File must be visible from inside the sandbox as /storage/...
            var ls = await container.ExecuteAsync("test -f /storage/roundtrip.bin && echo present", "/work", "", CancellationToken.None);
            ls.Stdout.ShouldContain("present");
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task WorkTmpfs_IsWritableAndExecutable()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // /work is scratch space for the non-root sandbox user: commands must
            // be able to create directories and files under it.
            var write = await container.ExecuteAsync(
                "mkdir -p /work/downloads && echo hi > /work/downloads/a.txt && cat /work/downloads/a.txt",
                "/work", "", CancellationToken.None);
            write.ExitCode.ShouldBe(0);
            write.Stdout.ShouldContain("hi");

            // DownloadMedia streams every downloaded file into /work/downloads.
            var payload = new byte[] { 1, 2, 3, 4, 5 };
            await using var source = new MemoryStream(payload);
            var path = await container.PutFileAsync(
                "/work/downloads/roundtrip.bin", source, payload.Length, true, CancellationToken.None);

            path.ShouldBe("/work/downloads/roundtrip.bin");

            var file = await container.GetFileAsync(path, CancellationToken.None);
            file.Length.ShouldBe(payload.Length);

            using var sink = new MemoryStream();
            await file.Stream.CopyToAsync(sink, CancellationToken.None);
            await file.Stream.DisposeAsync();
            sink.ToArray().ShouldBe(payload);

            // A script written into /work must be directly executable, not only
            // runnable through an interpreter (tmpfs is noexec by default).
            var script = await container.ExecuteAsync(
                "printf '#!/bin/sh\\necho ran\\n' > /work/t.sh && chmod +x /work/t.sh && /work/t.sh",
                "/work", "", CancellationToken.None);
            script.ExitCode.ShouldBe(0);
            script.Stdout.ShouldContain("ran");
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task GetFileAsync_RejectsSymlinkEscape()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);

            // Plant a symlink inside /storage pointing at the root filesystem.
            var ln = await container.ExecuteAsync("ln -s / /storage/escape", "/work", "", CancellationToken.None);
            ln.ExitCode.ShouldBe(0);

            // Reading through the symlink must be refused by the server.
            var ex = await Should.ThrowAsync<SandboxHttpException>(
                () => container.GetFileAsync("/storage/escape/etc/passwd", CancellationToken.None));

            ex.StatusCode.ShouldBe(400);
        }
        finally
        {
            await sandbox.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_StopsContainerButKeepsPersistentStorage()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];
        string? storageDir;
        string? containerId;
        var options = new SandboxOptions
        {
            DaemonUrl = DaemonUrl,
            ContainerStartTimeout = TimeSpan.FromSeconds(60),
            StorageBasePath = Path.Combine(Path.GetTempPath(), "dotto-sandbox-it-" + Guid.NewGuid().ToString("N")),
        };

        sandbox = CreateSandbox(options);

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            storageDir = sandbox.Metadata.HostStorageDir;
            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);
            containerId = container.ContainerId;

            Directory.Exists(storageDir).ShouldBeTrue();
        }
        finally
        {
            await sandbox.DisposeAsync();
        }

        // Assert — persistent storage survives
        Directory.Exists(storageDir).ShouldBeTrue();

        // Assert — container removed by sandboxd
        using var http = new HttpClient();
        var removed = false;
        for (var i = 0; i < 50; i++)
        {
            var resp = await http.PostAsync(
                $"{DaemonUrl}/sessions/{sandbox.Metadata.SessionId}/execute",
                new StringContent("{\"command\":\"true\"}", Encoding.UTF8, "application/json"));
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                removed = true;
                break;
            }
            await Task.Delay(100);
        }
        removed.ShouldBeTrue("Container should have been removed after dispose");

        if (Directory.Exists(storageDir)) Directory.Delete(storageDir, true);
        var storageBase = Path.GetDirectoryName(storageDir);
        if (storageBase != null && Directory.Exists(storageBase)) Directory.Delete(storageBase, true);
    }

    [Test]
    public async Task DisposeAsync_WithoutContainerStart_LeavesStorageAlone()
    {
        if (!IsRuntimeAvailable()) { Assert.Ignore("Container runtime not available"); }

        var sandbox = CreateSandbox();
        var sessionId = "it-" + Guid.NewGuid().ToString("N")[..8];
        string? storageDir;

        try
        {
            await sandbox.InitializeAsync(sessionId, 1, CancellationToken.None);
            storageDir = sandbox.Metadata.HostStorageDir;
            Directory.Exists(storageDir).ShouldBeTrue();
            // Don't call EnsureStartedAsync
        }
        finally
        {
            await sandbox.DisposeAsync();
        }

        // Assert
        Directory.Exists(storageDir).ShouldBeTrue();

        if (Directory.Exists(storageDir)) Directory.Delete(storageDir, true);
        var storageBase = Path.GetDirectoryName(storageDir);
        if (storageBase != null && Directory.Exists(storageBase)) Directory.Delete(storageBase, true);
    }
}
