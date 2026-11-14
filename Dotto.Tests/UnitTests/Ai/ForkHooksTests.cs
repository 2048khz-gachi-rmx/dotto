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
        store.LoadAsync(Author, "abc123", Arg.Any<CancellationToken>()).Returns(data);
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
        result.ShouldContain("abc123");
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
        run.Messages[1].Role.ShouldBe(ChatRole.User);
        run.Messages[1].Text.ShouldContain("abc123");
        run.Messages[1].Text.ShouldContain("what were we doing?");
        run.Messages.Skip(2).Select(message => message.Text)
            .ShouldBe(["earlier question", "earlier answer"]);

        feature.HasPending.ShouldBeFalse();
    }

    [Test]
    public async Task UnknownSessionParksNothing()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(null), Author);

        var result = (await Fork(tool, "abc123"))?.ToString();

        result.ShouldContain("No stored session");
        feature.HasPending.ShouldBeFalse();
    }

    [Test]
    public async Task UnreadableSessionFailsTheForkInsteadOfRestoringAFragment()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith("not json"), Author);

        var result = (await Fork(tool, "abc123"))?.ToString();

        result.ShouldContain("could not be read back");
        feature.HasPending.ShouldBeFalse();
    }

    [Test]
    public async Task AMalformedIdIsRejectedWithoutTouchingTheStore()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, store, Author);

        var result = (await Fork(tool, "nope"))?.ToString();

        result.ShouldContain("not a session id");
        await store.DidNotReceiveWithAnyArgs().LoadAsync(default, default!, default);
    }

    [Test]
    public async Task OnlyOneForkPerRun()
    {
        var feature = new SessionForkFeature();
        var tool = ForkSessionTool.Create(feature, StoreWith(SessionHistorySerializer.Serialize(Stored)), Author);

        await Fork(tool, "abc123");
        var second = (await Fork(tool, "abc123"))?.ToString();

        second.ShouldContain("already been forked");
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
