using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins the owned loop: one request per turn, tools fed back into the conversation, hooks running
/// their phase-one bodies before any step applies, fork by request replacement, drain-all steering,
/// and failures that never orphan another hook's work.
/// </summary>
public class AgentLoopTests
{
    [Test]
    public async Task AnswersWithoutHooks()
    {
        var harness = new Harness(Answer("hello"));

        await harness.RunAsync();

        harness.Run.StopReason.ShouldBe(AgentStopReason.Answered);
        harness.Run.Turn.ShouldBe(1);
        harness.Run.Messages.Length.ShouldBe(2);
        harness.Run.Messages[^1].Text.ShouldBe("hello");
        harness.Client.Requests.Count.ShouldBe(1);
    }

    [Test]
    public async Task ToolResultIsAppendedBeforeTheNextRequest()
    {
        var harness = new Harness(Call("echo", ("value", "hi")), Answer("done"));
        harness.Tool("echo", value => $"echo:{value}");

        await harness.RunAsync();

        harness.Run.Turn.ShouldBe(2);
        var toolMessage = harness.Run.Messages.Single(message => message.Role == ChatRole.Tool);
        var result = toolMessage.Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem();
        result.CallId.ShouldBe("call-1");
        result.Result.ShouldBe("echo:hi");

        var second = harness.Client.Requests[1];
        second[^2].Role.ShouldBe(ChatRole.Assistant);
        second[^1].Role.ShouldBe(ChatRole.Tool);
    }

    [Test]
    public async Task EveryHookBodyRunsBeforeAnyStep()
    {
        var events = new List<string>();
        var harness = new Harness(Answer("hello"));
        harness.Add(new Probe
        {
            Response = (_, _) =>
            {
                events.Add("a:body");
                return Hook.Sync(_ => events.Add("a:step"));
            }
        });
        harness.Add(new Probe
        {
            Response = (_, _) =>
            {
                events.Add("b:body");
                return Hook.Sync(_ => events.Add("b:step"));
            }
        });

        await harness.RunAsync();

        events.ShouldBe(new[] { "a:body", "b:body", "a:step", "b:step" });
    }

    [Test]
    public async Task EveryHooksWorkStartsBeforeTheFirstStepApplies()
    {
        var started = 0;
        var applied = new List<string>();
        var harness = new Harness(Answer("hello"));

        // Both bodies run before either step, so both round-trips are in flight at the same time.
        foreach (var name in new[] { "a", "b" })
        {
            harness.Add(new Probe
            {
                Response = (_, _) =>
                {
                    Interlocked.Increment(ref started);
                    return Hook.Seq(async (_, _) =>
                    {
                        applied.Add($"{name}:{started}");
                        await Task.Yield();
                    });
                }
            });
        }

        await harness.RunAsync();

        applied.ShouldBe(new[] { "a:2", "b:2" });
    }

    [Test]
    public async Task ForkReplacesTheRequestAndTheRun()
    {
        var harness = new Harness(Answer("after fork"), Answer("ignored"));
        harness.Add(new Probe
        {
            Request = (_, _) => Hook.Sync(run => run.ReplaceMessages([new ChatMessage(ChatRole.User, "restored")]))
        });

        await harness.RunAsync();

        var first = harness.Client.Requests[0];
        first.Count.ShouldBe(1);
        first[0].Text.ShouldBe("restored");
        harness.Run.Messages[0].Text.ShouldBe("restored");
        harness.Run.Messages.Length.ShouldBe(2);
    }

    [Test]
    public async Task RefusalSkipsExecutionAndBecomesTheResult()
    {
        var harness = new Harness(Call("echo", ("value", "hi")), Answer("ok"));
        var invocations = 0;
        harness.Tool("echo", value =>
        {
            invocations++;
            return value;
        });
        harness.Add(new Probe
        {
            ToolStarting = (call, _) =>
            {
                call.Refusal = "not allowed here";
                return Hook.Sync(_ => { });
            }
        });

        await harness.RunAsync();

        invocations.ShouldBe(0);
        LastResult(harness.Run.Messages).ShouldBe("not allowed here");
    }

    [Test]
    public async Task CompletedHookCanReplaceTheResult()
    {
        var harness = new Harness(Call("echo", ("value", "hi")), Answer("ok"));
        harness.Tool("echo", value => value);
        harness.Add(new Probe
        {
            ToolCompleted = (call, _) => Hook.Sync(_ => call.Result = "rewritten")
        });

        await harness.RunAsync();

        LastResult(harness.Run.Messages).ShouldBe("rewritten");
    }

    [Test]
    public async Task AFailingHookBodyDoesNotOrphanAnotherHooksStep()
    {
        var applied = 0;
        var completed = 0;
        var harness = new Harness(Answer("hello"));
        harness.Add(new Probe
        {
            Response = (_, _) =>
            {
                var pending = Task.FromResult(1);
                return Hook.Seq(async (_, _) =>
                {
                    await pending;
                    applied++;
                });
            }
        });
        harness.Add(new Probe
        {
            Response = (_, _) => throw new InvalidOperationException("boom"),
            RunCompleted = _ => Hook.Sync(_ => completed++)
        });

        var failure = await Should.ThrowAsync<AgentLoopHookException>(harness.RunAsync);

        failure.Failures.ShouldHaveSingleItem().Message.ShouldBe("boom");
        applied.ShouldBe(1);
        completed.ShouldBe(1);
    }

    [Test]
    public async Task AFailingStepDoesNotStopLaterSteps()
    {
        var later = 0;
        var harness = new Harness(Answer("hello"));
        harness.Add(new Probe
        {
            Response = (_, _) => Hook.Sync(_ => throw new InvalidOperationException("first"))
        });
        harness.Add(new Probe
        {
            Response = (_, _) => Hook.Sync(_ => later++)
        });

        var failure = await Should.ThrowAsync<AgentLoopHookException>(harness.RunAsync);

        later.ShouldBe(1);
        failure.Failures.ShouldHaveSingleItem().Message.ShouldBe("first");
    }

    [Test]
    public async Task SteeringReachesTheNextRequestWhileToolsKeepTheLoopGoing()
    {
        var queue = new SteeringQueue();
        var harness = new Harness(Call("echo", ("value", "x")), Answer("done"));
        harness.Tool("echo", value => value);
        harness.Add(new Probe
        {
            // Delivered at the start of a turn, so only a turn that is going to happen consumes it.
            Request = (_, _) => Hook.Sync(run => run.AppendRange(queue.DrainAll()))
        });
        harness.Client.OnRequest = count =>
        {
            if (count == 1)
            {
                queue.EnqueueFrom("alice", "first");
                queue.EnqueueFrom("bob", "second");
            }
        };

        await harness.RunAsync();

        queue.Count.ShouldBe(0);
        harness.Run.Turn.ShouldBe(2);
        harness.Client.Requests[1].ShouldContain(
            message => message.Text!.Contains("alice") && message.Text.Contains("first"));
        harness.Client.Requests[1].ShouldContain(
            message => message.Text!.Contains("bob") && message.Text.Contains("second"));
    }

    [Test]
    public async Task SteeringAfterTheAnswerDoesNotForceAnotherTurn()
    {
        var queue = new SteeringQueue();
        var harness = new Harness(Answer("done"));
        harness.Add(new Probe
        {
            Request = (_, _) => Hook.Sync(run => run.AppendRange(queue.DrainAll()))
        });
        harness.Client.OnRequest = _ =>
        {
            queue.EnqueueFrom("alice", "late");
            queue.EnqueueFrom("bob", "later");
        };

        await harness.RunAsync();

        // The run is over; the messages wait for the next invocation rather than re-prompting.
        harness.Run.Turn.ShouldBe(1);
        harness.Client.Requests.Count.ShouldBe(1);
        queue.Count.ShouldBe(2);
    }

    [Test]
    public async Task RequestContinueForcesAnotherTurn()
    {
        var harness = new Harness(Answer("first"), Answer("second"));
        harness.Add(new Probe
        {
            TurnCompleted = _ => Hook.Sync(run =>
            {
                if (run.Turn == 1)
                    run.RequestContinue();
            })
        });

        await harness.RunAsync();

        harness.Run.Turn.ShouldBe(2);
        harness.Run.Messages[^1].Text.ShouldBe("second");
    }

    [Test]
    public void FeaturesAreAddressableByType()
    {
        var features = new FeatureCollection();

        features.Get<Remembered>().ShouldBeNull();
        features.TryGet<Remembered>(out _).ShouldBeFalse();

        features.Set(new Remembered("first"));
        features.Get<Remembered>()!.Value.ShouldBe("first");

        features.Set(new Remembered("second"));
        features.Get<Remembered>()!.Value.ShouldBe("second");

        features.Remove<Remembered>().ShouldBeTrue();
        features.Remove<Remembered>().ShouldBeFalse();
    }

    [Test]
    public async Task ToolsHandStateToHooksThroughRunFeatures()
    {
        var harness = new Harness(Call("remember", ("value", "fork")), Answer("done"));

        // The tool reaches the run through its closure — no DI lookup, no ambient state.
        harness.Tool("remember", value =>
        {
            harness.Run.Features.Set(new Remembered(value));
            return value;
        });

        harness.Add(new Probe
        {
            Request = (run, _) => run.Features.TryGet<Remembered>(out var remembered)
                ? Hook.Sync(mutable => mutable.Append(new ChatMessage(ChatRole.User, $"recall {remembered.Value}")))
                : null
        });

        await harness.RunAsync();

        harness.Client.Requests[1].ShouldContain(message => message.Text == "recall fork");
    }

    [Test]
    public async Task RequestsAdvertiseTheToolsTheTurnAllows()
    {
        var harness = new Harness(Call("echo", ("value", "x")), Answer("done"));
        harness.Tool("echo", value => value);

        await harness.RunAsync();

        harness.Client.Options.ShouldAllBe(options => options != null && options.Tools!.Count == 1);
    }

    [Test]
    public async Task CancellationIsRecordedAndTheRunStillCompletes()
    {
        var harness = new Harness(Answer("never sent"));
        harness.Client.Throw = new OperationCanceledException();
        var completed = 0;
        harness.Add(new Probe { RunCompleted = _ => Hook.Sync(_ => completed++) });

        await Should.ThrowAsync<OperationCanceledException>(() => harness.RunAsync());

        harness.Run.StopReason.ShouldBe(AgentStopReason.Cancelled);
        completed.ShouldBe(1);
    }

    [Test]
    public async Task AHookFailureIsRecordedAsItsOwnStopReason()
    {
        var harness = new Harness(Answer("never sent"));
        harness.Add(new Probe { TurnCompleted = _ => throw new InvalidOperationException("boom") });

        await Should.ThrowAsync<AgentLoopHookException>(() => harness.RunAsync());

        harness.Run.StopReason.ShouldBe(AgentStopReason.HookFailure);
    }

    [Test]
    public async Task HooksSeeTheToolsTypedResult()
    {
        var harness = new Harness(Call("run", ("command", "false")), Answer("done"));
        harness.Tools.Add(new AgentTool(AIFunctionFactory.Create(
            (string command) => new CommandToolResult("Exit code: 1", 1, string.Empty, "nope"),
            new AIFunctionFactoryOptions
            {
                Name = "run",
                MarshalResult = (value, _, _) => ValueTask.FromResult(value),
                ExcludeResultSchema = true
            })));
        object? typed = null;
        harness.Add(new Probe
        {
            ToolCompleted = (call, _) =>
            {
                typed = call.TypedResult;
                return null;
            }
        });

        await harness.RunAsync();

        typed.ShouldBeOfType<CommandToolResult>().ExitCode.ShouldBe(1);
    }

    [Test]
    public async Task StopRequestedEndsTheRun()
    {
        var harness = new Harness(Answer("partial"), Answer("never"));
        harness.Add(new Probe
        {
            TurnCompleted = _ => Hook.Sync(run => run.Stop(AgentStopReason.TurnLimit))
        });

        await harness.RunAsync();

        harness.Client.Requests.Count.ShouldBe(1);
        harness.Run.StopReason.ShouldBe(AgentStopReason.TurnLimit);
    }

    [Test]
    public async Task AToolWithheldForTheTurnIsNotExecutable()
    {
        var harness = new Harness(Call("echo", ("value", "hi")), Answer("ok"));
        var invocations = 0;
        harness.Tool("echo", value =>
        {
            invocations++;
            return value;
        });
        harness.Add(new Probe
        {
            // Withholds every tool for this request, as a spent budget does.
            Request = (_, request) => Hook.Sync(_ => request.Tools = [])
        });

        await harness.RunAsync();

        invocations.ShouldBe(0);
        LastResult(harness.Run.Messages).ShouldBe("Unknown tool 'echo'.");
    }

    [Test]
    public async Task InputAddedAtRequestTimeDoesNotForceAnotherTurn()
    {
        var harness = new Harness(Answer("only"));
        harness.Add(new Probe
        {
            // Appending at request time is allowed; those messages are already in this request.
            Request = (_, _) => Hook.Sync(run => run.Append(new ChatMessage(ChatRole.User, "early")))
        });

        await harness.RunAsync();

        harness.Run.Turn.ShouldBe(1);
        harness.Client.Requests.Count.ShouldBe(1);
        harness.Client.Requests[0].ShouldContain(message => message.Text == "early");
    }

    [Test]
    public async Task TheFirstStopReasonWins()
    {
        var harness = new Harness(Answer("hello"));
        harness.Add(new Probe
        {
            TurnCompleted = _ => Hook.Sync(run => run.Stop(AgentStopReason.TurnLimit))
        });
        harness.Add(new Probe
        {
            TurnCompleted = _ => Hook.Sync(run => run.Stop(AgentStopReason.Answered))
        });

        await harness.RunAsync();

        harness.Run.StopReason.ShouldBe(AgentStopReason.TurnLimit);
    }

    [Test]
    public async Task MessagesAreASnapshotForBackgroundWork()
    {
        ImmutableArray<ChatMessage> captured = default;
        var harness = new Harness(Answer("hello"));
        harness.Add(new Probe
        {
            Request = (view, _) =>
            {
                captured = view.Messages;                       // taken before any step runs
                return Hook.Sync(run => run.Append(new ChatMessage(ChatRole.User, "later")));
            }
        });

        await harness.RunAsync();

        captured.Length.ShouldBe(1);                            // the snapshot did not grow
        harness.Run.Messages.Length.ShouldBe(3);
    }

    [Test]
    public async Task RunCompletedRunsWhenTheProviderFails()
    {
        var completed = 0;
        var harness = new Harness(Answer("unused"));
        harness.Add(new Probe
        {
            RunCompleted = _ => Hook.Sync(_ => completed++)
        });
        harness.Client.Throw = new InvalidOperationException("provider down");

        await Should.ThrowAsync<InvalidOperationException>(harness.RunAsync);

        completed.ShouldBe(1);
    }

    [Test]
    public async Task StreamedTextUpdatesAreAccumulated()
    {
        var run = new AgentRun { Messages = [new ChatMessage(ChatRole.User, "hi")] };

        await new AgentLoopRunner(new SplitTextChatClient("hel", "lo"), run, []).RunAsync(CancellationToken.None);

        run.Messages.Length.ShouldBe(2);
        run.Messages[^1].Text.ShouldBe("hello");
    }

    private static string LastResult(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Last()
            .Result
            .ShouldBeOfType<string>();

    private static ChatMessage Answer(string text) => new(ChatRole.Assistant, text);

    private static ChatMessage Call(string tool, params (string Key, object? Value)[] arguments) =>
        new(ChatRole.Assistant,
        [
            new FunctionCallContent(
                "call-1",
                tool,
                arguments.ToDictionary(argument => argument.Key, argument => argument.Value))
        ]);

    private sealed class Harness
    {
        private readonly ChatMessage[] _replies;
        private readonly List<IAgentLoopHooks> _hooks = [];
        public List<AgentTool> Tools { get; } = [];

        public Harness(params ChatMessage[] replies) => _replies = replies;

        public ScriptedChatClient Client { get; } = new();

        public AgentRun Run { get; } = new();

        public void Tool(string name, Func<string, string> implementation) =>
            Tools.Add(new AgentTool(AIFunctionFactory.Create(implementation, name)));

        public void Add(IAgentLoopHooks hooks) => _hooks.Add(hooks);

        public Task RunAsync()
        {
            var replies = _replies;
            Client.Replies = replies;
            Run.Messages = [new ChatMessage(ChatRole.User, "hi")];
            Run.Tools = Tools;
            return new AgentLoopRunner(Client, Run, _hooks).RunAsync(CancellationToken.None);
        }
    }

    /// <summary>Stands in for a feature such as a fork's restored history.</summary>
    public sealed class Remembered(string value)
    {
        public string Value { get; } = value;
    }

    /// <summary>A hook made of delegates, so each test states only the point it cares about.</summary>
    private sealed class Probe : IAgentLoopHooks
    {
        public Func<IReadOnlyAgentRun, AgentRequest, HookStep?>? Request { get; init; }

        public Func<IReadOnlyAgentRun, ChatResponse, HookStep?>? Response { get; init; }

        public Func<AgentToolCall, IReadOnlyAgentRun, HookStep?>? ToolStarting { get; init; }

        public Func<AgentToolCall, IReadOnlyAgentRun, HookStep?>? ToolCompleted { get; init; }

        public Func<IReadOnlyAgentRun, HookStep?>? TurnCompleted { get; init; }

        public Func<IReadOnlyAgentRun, HookStep?>? RunCompleted { get; init; }

        public HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct) =>
            Request?.Invoke(run, request);

        public HookStep? OnResponse(IReadOnlyAgentRun run, ChatResponse response, CancellationToken ct) =>
            Response?.Invoke(run, response);

        public HookStep? OnToolCallStarting(IReadOnlyAgentRun run, AgentToolCall call, CancellationToken ct) =>
            ToolStarting?.Invoke(call, run);

        public HookStep? OnToolCallCompleted(IReadOnlyAgentRun run, AgentToolCall call, CancellationToken ct) =>
            ToolCompleted?.Invoke(call, run);

        public HookStep? OnTurnCompleted(IReadOnlyAgentRun run, CancellationToken ct) =>
            TurnCompleted?.Invoke(run);

        public HookStep? OnRunCompleted(IReadOnlyAgentRun run, CancellationToken ct) =>
            RunCompleted?.Invoke(run);
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private int _index;

        public ChatMessage[] Replies { get; set; } = [];

        public Exception? Throw { get; set; }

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

            if (Throw is not null)
                throw Throw;

            var reply = Replies[Math.Min(_index++, Replies.Length - 1)];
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
