using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Tools;
using Dotto.Application.Abstractions.Ai;
using Microsoft.Extensions.AI;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The two halves of a fork: the tool validates and parks a stored session, and the hook swaps it
/// in at the start of the next turn, keeping today's system prompt.
/// </summary>
public class ForkHooksTests
{
    private const ulong Author = 7;

    private static readonly List<ChatMessage> Stored =
    [
        new(ChatRole.System, "yesterday's prompt"),
        new(ChatRole.User, "earlier question"),
        new(ChatRole.Assistant, "earlier answer")
    ];

    private static ISessionHistoryStore StoreWith(string? data)
    {
        var store = Substitute.For<ISessionHistoryStore>();
        store.LoadAsync(Author, "abc123", Arg.Any<CancellationToken>())
            .Returns(data is null
                ? null
                : new StoredSessionHistory(Author, "abc123", data, DateTime.UtcNow));
        return store;
    }

    private static async Task<object?> Fork(AIFunction tool, string sessionId) =>
        await tool.InvokeAsync(new AIFunctionArguments(
            new Dictionary<string, object?> { ["sessionId"] = sessionId }));

    [Test]
    public async Task ForkReplacesTheConversation_KeepingTodaysSystemPrompt()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(SessionHistorySerializer.Serialize(Stored)), Author);

        var result = (await Fork(tool, "abc123"))?.ToString();
        result.ShouldNotBeNull().ShouldContain("abc123");
        feature.HasPending.ShouldBeTrue();

        var run = new AgentRun
        {
            Messages =
            [
                new ChatMessage(ChatRole.System, "today's prompt"),
                new ChatMessage(ChatRole.User, "what were we doing?")
            ]
        };
        var step = new ForkHooks(feature).OnRequest(run, new AgentRequest([], new ChatOptions()), default);

        await step!(run, CancellationToken.None);

        run.Messages[0].Text.ShouldBe("today's prompt");
        run.Messages[1].Text.ShouldBe("earlier question");
        run.Messages[2].Text.ShouldBe("earlier answer");

        // The notice comes last: it only makes sense against the restored history.
        var notice = run.Messages[3];
        notice.Role.ShouldBe(ChatRole.User);
        notice.Text.ShouldContain("abc123");
        notice.Text.ShouldContain("what were we doing?");
        notice.Text.ShouldContain("/work/");
        notice.Text.ShouldContain("hardlink");
        notice.Text.ShouldContain("/storage/");

        feature.HasPending.ShouldBeFalse();
        feature.HasForked.ShouldBeTrue();
    }

    [Test]
    public async Task UnknownSessionParksNothing()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(null), Author);

        var result = (await Fork(tool, "abc123"))?.ToString();

        result.ShouldNotBeNull().ShouldContain("No stored session");
        feature.HasPending.ShouldBeFalse();
    }

    [Test]
    public async Task UnreadableSessionFailsTheForkInsteadOfRestoringAFragment()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith("not json"), Author);

        var result = (await Fork(tool, "abc123"))?.ToString();

        result.ShouldNotBeNull().ShouldContain("could not be read back");
        feature.HasPending.ShouldBeFalse();
    }

    [Test]
    public async Task AMalformedIdIsRejectedWithoutTouchingTheStore()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, store, Author);

        var result = (await Fork(tool, "nope"))?.ToString();

        result.ShouldNotBeNull().ShouldContain("not a session id");
        await store.DidNotReceiveWithAnyArgs().LoadAsync(default, default!, default);
    }

    [Test]
    public async Task ATrailingUnansweredToolCallIsDroppedFromTheRestore()
    {
        var stored = Stored.Append(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call_1", "ExecuteCommand",
                new Dictionary<string, object?> { ["command"] = "ls" })
        ]));

        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(SessionHistorySerializer.Serialize(stored)), Author);
        await Fork(tool, "abc123");

        var run = new AgentRun { Messages = [new ChatMessage(ChatRole.System, "prompt")] };
        await new ForkHooks(feature).OnRequest(run, new AgentRequest([], new ChatOptions()), default)!(run, default);

        run.Messages.Select(message => message.Role).ShouldBe(
            [ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User]);
        run.Messages[2].Text.ShouldBe("earlier answer");
    }

    [Test]
    public async Task OnlyOneForkPerRun()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(SessionHistorySerializer.Serialize(Stored)), Author);

        await Fork(tool, "abc123");

        var run = new AgentRun { Messages = [new ChatMessage(ChatRole.System, "prompt")] };
        await new ForkHooks(feature).OnRequest(run, new AgentRequest([], new ChatOptions()), default)!(run, default);

        var second = (await Fork(tool, "abc123"))?.ToString();

        second.ShouldNotBeNull().ShouldContain("already forked a session");
    }

    [Test]
    public async Task ForkRestoresTheStoredWorkBeforeApplyingTheConversation()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(SessionHistorySerializer.Serialize(Stored)), Author);
        await Fork(tool, "abc123");

        string? restoredSource = null;
        var run = new AgentRun { Messages = [new ChatMessage(ChatRole.System, "prompt")] };
        var step = new ForkHooks(feature, (sourceId, _) =>
        {
            restoredSource = sourceId;
            return Task.CompletedTask;
        }).OnRequest(run, new AgentRequest([], new ChatOptions()), default);

        await step!(run, CancellationToken.None);

        restoredSource.ShouldBe("abc123");
        run.Messages[1].Text.ShouldBe("earlier question");
        feature.HasForked.ShouldBeTrue();
    }

    [Test]
    public void NoPendingForkLeavesTheRequestAlone()
    {
        var run = new AgentRun { Messages = [new ChatMessage(ChatRole.User, "hi")] };

        new ForkHooks(new SessionForkFeature())
            .OnRequest(run, new AgentRequest([], new ChatOptions()), default)
            .ShouldBeNull();
    }
}
