using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Dotto.Ai.Mcp;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpHttpGuardTests
{
    [Test]
    public void DiscoveryBudgetIsSharedAcrossResponses()
    {
        var budget = new McpDiscoveryBudget(10);

        budget.Add(6);
        budget.Total.ShouldBe(6);

        Should.Throw<McpDiscoveryLimitExceededException>(() => budget.Add(5));
    }

    [Test]
    public void DiscoveryBudgetStopsCountingAfterDiscovery()
    {
        var budget = new McpDiscoveryBudget(10);

        budget.Close();
        budget.Add(100);

        budget.Total.ShouldBe(0);
        Should.NotThrow(() => budget.Add(100));
    }

    [Test]
    public async Task PerResponseCeilingRejectsAnOversizedBody()
    {
        var handler = new McpResponseLimitHandler(
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[100])
            }),
            maxResponseBytes: 10,
            discoveryBudget: new McpDiscoveryBudget(1_000));

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://good.example/mcp");
        using var invoker = new HttpMessageInvoker(handler);

        var error = await Should.ThrowAsync<IOException>(
            () => invoker.SendAsync(request, CancellationToken.None));

        error.Message.ShouldContain("per-response ceiling");
    }

    [Test]
    public async Task UserConnectCallbackRejectsLoopback()
    {
        var policy = new McpConnectionPolicy();
        var handler = policy.CreateHandler(
            new McpServerDefinition("server", new Uri("https://localhost/mcp"), null, null, false));
        var callback = handler.ConnectCallback.ShouldNotBeNull();

        // SocketsHttpConnectionContext has no public constructor; the callback only reads DnsEndPoint.
        var constructor = typeof(SocketsHttpConnectionContext).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(DnsEndPoint), typeof(HttpRequestMessage)]);
        var context = (SocketsHttpConnectionContext)constructor!.Invoke(
            [new DnsEndPoint("localhost", 80), new HttpRequestMessage()]);

        var error = await Should.ThrowAsync<HttpRequestException>(async () =>
            await callback(context, CancellationToken.None));

        error.Message.ShouldContain("non-public address");
    }

    [Test]
    public async Task CrossOriginRedirectIsRefused()
    {
        var handler = new SameOriginRedirectHandler(new StubHandler(_ =>
            Redirect("https://evil.example/mcp")));

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://good.example/mcp");
        using var invoker = new HttpMessageInvoker(handler);

        var error = await Should.ThrowAsync<HttpRequestException>(
            () => invoker.SendAsync(request, CancellationToken.None));

        error.Message.ShouldContain("different origin");
    }

    [Test]
    public async Task SameOriginRedirectIsFollowed()
    {
        var calls = 0;
        var handler = new SameOriginRedirectHandler(new StubHandler(request =>
        {
            calls++;
            return calls == 1 ? Redirect("https://good.example/other") : Ok();
        }));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://good.example/mcp");
        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(request, CancellationToken.None);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        calls.ShouldBe(2);
    }

    [Test]
    public async Task RedirectLimitIsEnforced()
    {
        var handler = new SameOriginRedirectHandler(new StubHandler(_ =>
            Redirect("https://good.example/next")));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://good.example/mcp");
        using var invoker = new HttpMessageInvoker(handler);

        var error = await Should.ThrowAsync<HttpRequestException>(
            () => invoker.SendAsync(request, CancellationToken.None));

        error.Message.ShouldContain("redirect limit");
    }

    [Test]
    public async Task SameOriginRedirectPreservesTheRequestBody()
    {
        var bodies = new List<string>();
        var calls = 0;

        var handler = new SameOriginRedirectHandler(new StubHandler(request =>
        {
            bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            calls++;
            return calls == 1 ? Redirect("https://good.example/other") : Ok();
        }));

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://good.example/mcp")
        {
            Content = new StringContent("hello", Encoding.UTF8, "application/json")
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(request, CancellationToken.None);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        bodies.ShouldBe(["hello", "hello"]);
    }

    [Test]
    public async Task RedirectWithoutALocationIsReturnedAsIs()
    {
        var handler = new SameOriginRedirectHandler(
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://good.example/mcp");
        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(request, CancellationToken.None);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Redirect)
    {
        Headers = { Location = new Uri(location) }
    };

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
