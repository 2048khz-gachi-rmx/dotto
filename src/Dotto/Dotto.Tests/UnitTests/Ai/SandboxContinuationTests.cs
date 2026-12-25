using System.Net;
using System.Text;
using System.Text.Json;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class SandboxContinuationTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static (Sandbox Sandbox, RecordingHandler Handler, string StorageRoot) CreateSandbox(
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotto-sandbox-" + Guid.NewGuid().ToString("N"));
        var handler = new RecordingHandler(respond ?? (_ => Json(HttpStatusCode.OK, "{\"containerId\":\"cid-1\"}")));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://sandboxd.test/") };
        var daemon = new SandboxDaemonClient(http, null);
        var sandbox = new Sandbox(
            Options.Create(new SandboxOptions
            {
                Enabled = true,
                StorageBasePath = root,
                ContainerStartTimeout = TimeSpan.FromSeconds(5)
            }),
            NullLogger<Sandbox>.Instance,
            daemon);
        return (sandbox, handler, root);
    }

    [Test]
    public async Task EnsureSendsCompositeSessionCallerAndForkFrom()
    {
        var (sandbox, handler, root) = CreateSandbox();
        try
        {
            var meta = await sandbox.InitializeAsync("42-abc123", 42, CancellationToken.None, "41-xyz789");
            meta.SessionId.ShouldBe("42-abc123");
            meta.HostStorageDir.ShouldBe(Path.Combine(root, "42"));

            var container = await sandbox.EnsureStartedAsync(CancellationToken.None);
            container.ContainerId.ShouldBe("cid-1");

            var request = handler.Requests.ShouldHaveSingleItem();
            request.Method.ShouldBe(HttpMethod.Post);
            request.Path.ShouldBe("/sessions/42-abc123/ensure");
            using var json = JsonDocument.Parse(request.Body);
            json.RootElement.GetProperty("callerId").GetString().ShouldBe("42");
            json.RootElement.GetProperty("forkFromSessionId").GetString().ShouldBe("41-xyz789");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task FreshRunEnsureOmitsForkFromAndStoresCallerSeparately()
    {
        var (sandbox, handler, root) = CreateSandbox();
        try
        {
            var meta = await sandbox.InitializeAsync("42-abc123", 42, CancellationToken.None);
            meta.ForkFromSessionId.ShouldBeNull();
            await sandbox.EnsureStartedAsync(CancellationToken.None);

            var request = handler.Requests.ShouldHaveSingleItem();
            request.Path.ShouldBe("/sessions/42-abc123/ensure");
            using var json = JsonDocument.Parse(request.Body);
            json.RootElement.GetProperty("callerId").GetString().ShouldBe("42");
            json.RootElement.TryGetProperty("forkFromSessionId", out _).ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task Ensure409SurfacesWithoutDisposingTheTarget()
    {
        var (sandbox, handler, root) = CreateSandbox(
            _ => Json(HttpStatusCode.Conflict, "{\"error\":\"fork source session is active\"}"));
        try
        {
            await sandbox.InitializeAsync("42-abc123", 42, CancellationToken.None, "41-xyz789");

            var thrown = await Should.ThrowAsync<SandboxHttpException>(
                () => sandbox.EnsureStartedAsync(CancellationToken.None));

            thrown.StatusCode.ShouldBe(409);
            handler.Requests.Count.ShouldBe(1);
            handler.Requests.ShouldAllBe(request => request.Method == HttpMethod.Post);
            handler.Requests.ShouldNotContain(request => request.Method == HttpMethod.Delete);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task OtherEnsureFailuresStillDisposeBySessionId()
    {
        var (sandbox, handler, root) = CreateSandbox(
            _ => Json(HttpStatusCode.InternalServerError, "{\"error\":\"boom\"}"));
        try
        {
            await sandbox.InitializeAsync("42-abc123", 42, CancellationToken.None);
            await Should.ThrowAsync<SandboxHttpException>(
                () => sandbox.EnsureStartedAsync(CancellationToken.None));

            handler.Requests.Any(request => request.Method == HttpMethod.Delete &&
                                            request.Path.StartsWith("/sessions/42-abc123", StringComparison.Ordinal))
                .ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
