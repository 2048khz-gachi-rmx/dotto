using System.Runtime.CompilerServices;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins the owned loop's contract: one request per turn, tools fed back into the conversation,
/// the turn budget enforced by refusing calls, steering delivered after tool results, and tool
/// failures arriving as text rather than as exceptions.
/// </summary>
public class AgentLoopTests
{
    [Test]
    public async Task AnswersWithoutTools()
    {
        var harness = new Harness(10, Answer("hello"));

        var result = await harness.RunAsync();

        result.StopReason.ShouldBe(AgentStopReason.Answered);
        result.Turns.ShouldBe(1);
        result.Text.ShouldBe("hello");
        harness.Client.Requests.Count.ShouldBe(1);
        harness.Messages.Count.ShouldBe(2);
        harness.Messages[^1].Role.ShouldBe(ChatRole.Assistant);
    }

    [Test]
    public async Task ToolResultIsAppendedBeforeTheNextRequest()
    {
        var harness = new Harness(10, Call("echo", ("value", "hi")), Answer("done"));
        harness.Tool("echo", value => $"echo:{value}");

        var result = await harness.RunAsync();

        result.StopReason.ShouldBe(AgentStopReason.Answered);
        result.Turns.ShouldBe(2);

        var toolMessage = harness.Messages.Single(message => message.Role == ChatRole.Tool);
        var content = toolMessage.Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem();
        content.CallId.ShouldBe("call-1");
        content.Result.ShouldBe("echo:hi");

        // The second request saw the assistant call and its result, in that order.
        var second = harness.Client.Requests[1];
        second[^2].Role.ShouldBe(ChatRole.Assistant);
        second[^1].Role.ShouldBe(ChatRole.Tool);

        var call = harness.Progress.Calls.ShouldHaveSingleItem();
        call.Executed.ShouldBeTrue();
        call.ToolName.ShouldBe("echo");
    }

    [Test]
    public async Task BudgetExhaustionRefusesCallsThenForcesAToolFreeAnswer()
    {
        var harness = new Harness(
            1,
            Call("echo", ("value", "one")),
            Call("echo", ("value", "two")),
            Answer("out of turns"));
        harness.Tool("echo", value => $"echo:{value}");

        var result = await harness.RunAsync();

        result.StopReason.ShouldBe(AgentStopReason.TurnLimit);
        result.RefusedCalls.ShouldBe(1);
        result.Text.ShouldBe("out of turns");

        // The refused call carries the notice the model has to read.
        LastResult(harness.Messages).ShouldBe(AgentProgress.TurnLimitNotice);

        // The last request advertises no tools at all, so the model has to answer.
        var final = harness.Client.Options[^1];
        final.ShouldNotBeNull();
        final.Tools.ShouldNotBeNull();
        final.Tools.ShouldBeEmpty();
        final.ToolMode.ShouldBe(ChatToolMode.None);
    }

    [Test]
    public async Task SteeringIsDeliveredOnePerTurnAfterToolResults()
    {
        var queue = new SteeringQueue();
        var harness = new Harness(10, Call("echo", ("value", "x")), Answer("after steering"))
        {
            Steering = queue
        };
        harness.Tool("echo", value => $"echo:{value}");
        harness.OnRequest = count =>
        {
            if (count == 1)
            {
                queue.EnqueueFrom("alice", "first");
                queue.EnqueueFrom("bob", "second");
            }
        };

        var result = await harness.RunAsync();

        // One message per turn, and each delivered message keeps the loop alive, so both arrive.
        queue.Count.ShouldBe(0);
        result.Turns.ShouldBe(3);
        result.Text.ShouldBe("after steering");

        var steered = harness.Messages.FindIndex(message =>
            message.Role == ChatRole.User && message.Text == "alice: first");
        steered.ShouldBeGreaterThan(0);
        harness.Messages[steered - 1].Role.ShouldBe(ChatRole.Tool);
        harness.Messages.ShouldContain(message => message.Text == "bob: second");
    }

    [Test]
    public async Task SteeringKeepsTheRunAliveWhenTheModelAlreadyAnswered()
    {
        var queue = new SteeringQueue();
        var harness = new Harness(10, Answer("early"), Answer("late")) { Steering = queue };
        harness.OnRequest = count =>
        {
            if (count == 1)
                queue.EnqueueFrom("alice", "one more thing");
        };

        var result = await harness.RunAsync();

        result.Turns.ShouldBe(2);
        result.Text.ShouldBe("late");
        harness.Client.Requests.Count.ShouldBe(2);
        harness.Messages.ShouldContain(message => message.Text == "alice: one more thing");
    }

    [Test]
    public async Task ToolReportedFailureIsModelVisible()
    {
        var harness = new Harness(10, Call("fail", ("value", "ignored")), Answer("handled"));
        harness.Tool("fail", Throws(new ToolFailureException("sandbox said no")));

        var result = await harness.RunAsync();

        result.StopReason.ShouldBe(AgentStopReason.Answered);
        LastResult(harness.Messages).ShouldBe("sandbox said no");
        harness.Progress.Calls.ShouldHaveSingleItem().Failed.ShouldBeTrue();
    }

    [Test]
    public async Task UnexpectedToolExceptionBecomesAResultInsteadOfEndingTheRun()
    {
        var harness = new Harness(10, Call("boom", ("value", "ignored")), Answer("recovered"));
        harness.Tool("boom", Throws(new InvalidOperationException("kaboom")));

        var result = await harness.RunAsync();

        result.StopReason.ShouldBe(AgentStopReason.Answered);
        result.Text.ShouldBe("recovered");
        LastResult(harness.Messages).ShouldContain("kaboom");
        harness.Progress.Calls.ShouldHaveSingleItem().Failed.ShouldBeTrue();
    }

    [Test]
    public async Task UnknownToolIsReportedToTheModel()
    {
        var harness = new Harness(10, Call("missing", ("value", "x")), Answer("ok"));

        var result = await harness.RunAsync();

        result.StopReason.ShouldBe(AgentStopReason.Answered);
        LastResult(harness.Messages).ShouldBe("Unknown tool 'missing'.");
    }

    [Test]
    public async Task StreamedTextUpdatesAreAccumulated()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "hi") };

        var result = await AgentLoopRunner.RunAsync(
            new AgentLoopRequest
            {
                Client = new SplitTextChatClient("hel", "lo"),
                Messages = messages,
                Progress = new AgentProgress(10)
            },
            CancellationToken.None);

        result.Text.ShouldBe("hello");
        messages.Count.ShouldBe(2);
        messages[1].Role.ShouldBe(ChatRole.Assistant);
    }

    [Test]
    public async Task ExemptToolsRunAfterTheBudgetIsSpent()
    {
        var harness = new Harness(
            1,
            Call("upload", ("value", "file")),
            Call("upload", ("value", "file")),
            Answer("sent"));
        harness.Tool("upload", value => value, exemptFromTurnLimit: true);

        var result = await harness.RunAsync();

        result.RefusedCalls.ShouldBe(0);
        harness.Progress.Calls.Count.ShouldBe(2);
        harness.Progress.Calls.ShouldAllBe(call => call.Executed);
        result.Text.ShouldBe("sent");
    }

    private static string LastResult(IReadOnlyList<ChatMessage> messages) =>
        messages.SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Last()
            .Result
            .ShouldBeOfType<string>();

    private static ChatMessage Answer(string text) =>
        new(ChatRole.Assistant, text);

    private static ChatMessage Call(string tool, params (string Key, object? Value)[] arguments) =>
        new(ChatRole.Assistant,
        [
            new FunctionCallContent(
                "call-1",
                tool,
                arguments.ToDictionary(argument => argument.Key, argument => argument.Value))
        ]);

    private static Func<string, string> Throws(Exception exception) =>
        value => throw exception;

    private sealed class Harness : IDisposable
    {
        private readonly List<AgentTool> _tools = [];

        public Harness(int maxTurns, params ChatMessage[] replies)
        {
            Progress = new AgentProgress(maxTurns);
            Client = new ScriptedChatClient(replies);
        }

        public List<ChatMessage> Messages { get; } = [new(ChatRole.User, "hi")];

        public AgentProgress Progress { get; }

        public ScriptedChatClient Client { get; }

        public ISteeringSource? Steering { get; init; }

        public Action<int>? OnRequest
        {
            get => Client.OnRequest;
            set => Client.OnRequest = value;
        }

        public void Tool(string name, Func<string, string> implementation, bool exemptFromTurnLimit = false) =>
            _tools.Add(new AgentTool(
                AIFunctionFactory.Create(implementation, name), exemptFromTurnLimit));

        public Task<AgentLoopResult> RunAsync() =>
            AgentLoopRunner.RunAsync(
                new AgentLoopRequest
                {
                    Client = Client,
                    Messages = Messages,
                    Progress = Progress,
                    Tools = _tools,
                    Steering = Steering
                },
                CancellationToken.None);

        public void Dispose() => Client.Dispose();
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly ChatMessage[] _replies;
        private int _index;

        public ScriptedChatClient(params ChatMessage[] replies) => _replies = replies;

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];
        public List<ChatOptions?> Options { get; } = [];
        public Action<int>? OnRequest { get; set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("the loop streams");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            Options.Add(options);
            OnRequest?.Invoke(Requests.Count);

            var reply = _replies[Math.Min(_index++, _replies.Length - 1)];
            foreach (var content in reply.Contents)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);

            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class SplitTextChatClient : IChatClient
    {
        private readonly string[] _chunks;

        public SplitTextChatClient(params string[] chunks) => _chunks = chunks;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("the loop streams");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var chunk in _chunks)
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);

            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
