using System.ComponentModel;
using Dotto.Ai;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Http;
using Dotto.Ai.Images;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Tools;
using Dotto.MediaWorker;
using Microsoft.Extensions.AI;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// End to end through the real loop: a triggering image is in the initial request, and an image a
/// tool loads is delivered on the very next request, right after the tool message.
/// </summary>
public class ImageLoopTests
{
    [Test]
    public async Task ATriggeringImage_IsInTheFirstRequest()
    {
        var image = new DataContent(new ReadOnlyMemory<byte>([7, 7, 7]), "image/png");
        var client = new ScriptedChatClient(answer: "A cat.");

        var run = new AgentRun
        {
            Messages =
            [
                new ChatMessage(ChatRole.User,
                [
                    new TextContent("<prompt>what is this</prompt>"),
                    image
                ])
            ],
            Options = new ChatOptions()
        };

        await new AgentLoopRunner(client, run, []).RunAsync(CancellationToken.None);

        var first = client.Requests[0];
        first[0].Contents.OfType<DataContent>().Count().ShouldBe(1);
    }

    [Test]
    public async Task AToolLoadedImage_ReachesTheNextRequest_AfterTheToolMessage()
    {
        var inbox = new ImageInbox(4);
        var tools = new ImageTools(
            inbox,
            new ImagePipeline(new ImageOptions(), new NoWorker()),
            new HttpImageFetcher(new ImageOptions()),
            SandboxReturning(ImageProbeTests.Png(24, 18)));

        var readTool = AIFunctionFactory.Create(
            typeof(ImageTools).GetMethod(nameof(ImageTools.ReadImageFromSandbox))!,
            tools,
            new AIFunctionFactoryOptions { Name = "ReadImageFromSandbox", ExcludeResultSchema = true });

        var client = new ScriptedChatClient(
            new FunctionCallContent("call-1", "ReadImageFromSandbox",
                new Dictionary<string, object?> { ["sandboxPath"] = "/work/cat.png" }),
            answer: "It is a small grey cat.");

        var run = new AgentRun
        {
            Messages = [new ChatMessage(ChatRole.User, "what is in /work/cat.png?")],
            Tools = [new AgentTool(readTool)],
            Options = new ChatOptions()
        };

        await new AgentLoopRunner(client, run, [new ImageDeliveryHooks(inbox)])
            .RunAsync(CancellationToken.None);

        // First request: nothing but the prompt.
        client.Requests[0].SelectMany(message => message.Contents).OfType<DataContent>().ShouldBeEmpty();

        // Second request: the tool message, then a user message carrying the image.
        var second = client.Requests[1].ToList();
        var toolIndex = second.FindLastIndex(message => message.Role == ChatRole.Tool);
        toolIndex.ShouldBeGreaterThanOrEqualTo(0);

        var imageIndex = second.FindIndex(message => message.Contents.OfType<DataContent>().Any());
        imageIndex.ShouldBe(toolIndex + 1);
        second[imageIndex].Role.ShouldBe(ChatRole.User);

        // And it stays in the conversation the run keeps.
        run.Messages.SelectMany(message => message.Contents).OfType<DataContent>().Count().ShouldBe(1);
        client.Requests[^1].SelectMany(message => message.Contents).OfType<DataContent>().Count().ShouldBe(1);
    }

    private static ISandbox SandboxReturning(byte[] content)    {
        var container = Substitute.For<ISandboxContainer>();
        container.GetFileAsync("/work/cat.png", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SandboxFile(new MemoryStream(content, writable: false), content.Length)));

        var sandbox = Substitute.For<ISandbox>();
        sandbox.EnsureStartedAsync(Arg.Any<CancellationToken>()).Returns(container);
        return sandbox;
    }

    /// <summary>
    /// Answers the first request with a tool call, the second and any later one with the answer,
    /// recording the conversation it was sent each time.
    /// </summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly FunctionCallContent? _call;
        private readonly string _answer;

        public ScriptedChatClient(FunctionCallContent? call = null, string answer = "")
        {
            _call = call;
            _answer = answer;
        }

        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Next(messages));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in Next(messages).ToChatResponseUpdates())
                yield return update;

            await Task.CompletedTask;
        }

        private ChatResponse Next(IEnumerable<ChatMessage> messages)
        {
            Requests.Add(messages.ToList());

            return Requests.Count == 1 && _call is not null
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [_call]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, _answer));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class NoWorker : IMediaWorkerClient
    {
        public Task<IReadOnlyList<WorkerProbeEntry>> ProbeAsync(
            string query, int maxEntries, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerDownloadJob> StartDownloadAsync(
            string query, IReadOnlyList<WorkerDownloadSelection> entries,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerCompressionResult> CompressAsync(
            Stream input, long? length, string method, int crf, int audioBitrateKbps,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerImageResult> NormalizeImageAsync(
            Stream input, long length, int maxDimension, string format, bool animated,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("this test never needs normalization");
    }
}
