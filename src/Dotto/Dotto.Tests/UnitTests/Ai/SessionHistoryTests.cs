using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Application.Abstractions.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class SessionHistoryTests
{
    [Test]
    public async Task WritesTheConversationOnceWhenTheRunEnds()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        store.SaveAsync(default, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(true));
        var createdOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);
        var hooks = new SessionHistoryHooks(store, 41, "abc123", createdOn, NullLogger.Instance);

        var run = new AgentRun
        {
            Messages =
            [
                new ChatMessage(ChatRole.System, "prompt"),
                new ChatMessage(ChatRole.User, "hello"),
                new ChatMessage(ChatRole.Assistant, "hi there")
            ]
        };

        await hooks.OnRunCompleted(run, CancellationToken.None)!(run, CancellationToken.None);

        await store.Received(1).SaveAsync(
            41, "abc123", Arg.Any<string>(), createdOn, Arg.Any<CancellationToken>());

        var data = (string)store.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(ISessionHistoryStore.SaveAsync))
            .GetArguments()[2]!;

        SessionHistorySerializer.TryDeserialize(data, out var restored).ShouldBeTrue();
        restored.Select(message => message.Text).ShouldBe(["prompt", "hello", "hi there"]);
    }

    [Test]
    public async Task StoredHistory_CarriesNoImagePayloadAndStillRestoresItsText()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        store.SaveAsync(default, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(true));
        var hooks = new SessionHistoryHooks(store, 41, "abc123", DateTime.UnixEpoch, NullLogger.Instance);

        var image = new DataContent(new ReadOnlyMemory<byte>(new byte[4096].Select(_ => (byte)0xFF).ToArray()), "image/png");
        var run = new AgentRun
        {
            Messages =
            [
                new ChatMessage(ChatRole.User, "hello"),
                new ChatMessage(ChatRole.User, [new TextContent("here it is"), image]),
                new ChatMessage(ChatRole.Assistant, "nice picture")
            ]
        };

        await hooks.OnRunCompleted(run, CancellationToken.None)!(run, CancellationToken.None);

        var data = (string)store.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(ISessionHistoryStore.SaveAsync))
            .GetArguments()[2]!;

        // A megabyte of base64 would be in here; the placeholder and media type are what is left.
        data.ShouldNotContain("data:image");
        data.Length.ShouldBeLessThan(4096);
        SessionHistorySerializer.TryDeserialize(data, out var restored).ShouldBeTrue();
        restored.Select(message => message.Text).ShouldBe(
            ["hello", $"here it is{SessionHistorySerializer.ImagePlaceholder} (image/png)", "nice picture"]);
        restored.SelectMany(message => message.Contents).OfType<DataContent>().ShouldBeEmpty();
    }

    [Test]
    public void AStoredSessionKeepsItsShapesThroughTheRoundTrip()
    {
        const string callId = "call_1";
        var original = new List<ChatMessage>
        {
            new(ChatRole.System, "prompt"),
            new(ChatRole.User, "open the file"),
            new(ChatRole.Assistant, new List<AIContent>
            {
                new TextReasoningContent("thinking") { ProtectedData = "sealed" },
                new FunctionCallContent(
                    callId, "ReadFile", new Dictionary<string, object?> { ["path"] = "a.txt" })
            }),
            new(ChatRole.Tool, [new FunctionResultContent(callId, "contents")]),
            new(ChatRole.Assistant, "done")
        };

        SessionHistorySerializer.TryDeserialize(SessionHistorySerializer.Serialize(original), out var restored)
            .ShouldBeTrue();

        restored.Select(message => message.Role).ShouldBe(
            [ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant]);

        var reasoning = restored[2].Contents.OfType<TextReasoningContent>().Single();
        reasoning.Text.ShouldBe("thinking");
        reasoning.ProtectedData.ShouldBe("sealed");

        var call = restored[2].Contents.OfType<FunctionCallContent>().Single();
        call.CallId.ShouldBe(callId);
        call.Name.ShouldBe("ReadFile");
        call.Arguments!["path"]!.ToString().ShouldBe("a.txt");

        var result = restored[3].Contents.OfType<FunctionResultContent>().Single();
        result.CallId.ShouldBe(callId);
        result.Result!.ToString().ShouldBe("contents");

        restored[4].Text.ShouldBe("done");
    }

    [Test]
    public void DoesNotWriteARunThatNeverReachedTheAssistant()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        var hooks = new SessionHistoryHooks(store, 41, "abc123", DateTime.UtcNow, NullLogger.Instance);
        var run = new AgentRun { Messages = [new ChatMessage(ChatRole.User, "hello")] };

        hooks.OnRunCompleted(run, CancellationToken.None).ShouldBeNull();
    }
}

public class SessionIdsTests
{
    [Test]
    public void IdsAreSixBase62Characters()
    {
        for (var i = 0; i < 50; i++)
        {
            var id = SessionIds.New();
            id.Length.ShouldBe(SessionIds.Length);
            id.ShouldAllBe(character => char.IsAsciiLetterOrDigit(character));
        }

        SessionIds.New().ShouldNotBe(SessionIds.New());
    }

    [Test]
    public async Task AnUnreachableStoreYieldsAnUnverifiedId()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(default, default!, default)
            .ReturnsForAnyArgs<bool>(_ => throw new InvalidOperationException("db down"));

        var id = await SessionIds.MintAsync(store, new ActiveSessionRegistry(), 41);

        id.Length.ShouldBe(SessionIds.Length);
    }

    [Test]
    public async Task ACollisionIsRetried()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(default, default!, default).ReturnsForAnyArgs(true);

        var id = await SessionIds.MintAsync(store, new ActiveSessionRegistry(), 41);

        id.Length.ShouldBe(SessionIds.Length);
        await store.Received(3).ExistsAsync(41, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}

public class SteeringRegistryTests
{
    [Test]
    public void SteersOnlyWhileARunIsRegistered()
    {
        var registry = new SteeringRegistry();
        var queue = new SteeringQueue();

        registry.TrySteer(1, "alice", "before").ShouldBeFalse();

        using (registry.Register(1, queue))
        {
            registry.TrySteer(1, "alice", "during").ShouldBeTrue();
            queue.Count.ShouldBe(1);
        }

        registry.TrySteer(1, "alice", "after").ShouldBeFalse();
    }

    [Test]
    public void EveryRunInTheChannelReceivesTheMessage()
    {
        var registry = new SteeringRegistry();
        var first = new SteeringQueue();
        var second = new SteeringQueue();
        using var a = registry.Register(1, first);
        using var b = registry.Register(1, second);

        registry.TrySteer(1, "alice", "hi").ShouldBeTrue();

        first.Count.ShouldBe(1);
        second.Count.ShouldBe(1);
    }

    [Test]
    public void AnOlderRunDoesNotUnregisterANewerOne()
    {
        var registry = new SteeringRegistry();
        var older = registry.Register(1, new SteeringQueue());
        var newerQueue = new SteeringQueue();
        registry.Register(1, newerQueue);

        older.Dispose();

        registry.TrySteer(1, "alice", "still here").ShouldBeTrue();
        newerQueue.Count.ShouldBe(1);
    }
}
