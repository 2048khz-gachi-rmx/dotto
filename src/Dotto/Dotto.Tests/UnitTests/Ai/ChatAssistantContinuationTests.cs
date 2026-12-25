using System.Runtime.CompilerServices;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Images;
using Dotto.Ai.Mcp;
using Dotto.Ai.Prompts;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Dotto.Tests.Mocks;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class ChatAssistantContinuationTests
{
    private static readonly AiSettings Settings = new()
    {
        BaseUrl = new Uri("http://localhost"),
        ApiKey = "test",
        AssistantModel = "test",
        ChatAssistant = new ChatAssistantSettings()
    };

    private static readonly DateTime OriginalCreatedOn =
        new(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc);

    [Test]
    public async Task StoredConversationRestoreDropsLeadingSystemAndDanglingToolCall()
    {
        var stored = new[]
        {
            new ChatMessage(ChatRole.System, "old prompt"),
            new ChatMessage(ChatRole.User, "hello"),
            new ChatMessage(ChatRole.System, "mid-conversation note"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call1", "T", null)])
        };

        var restored = StoredConversation.Restore([.. stored]);

        restored.Select(message => message.Text).ShouldBe(["hello", "mid-conversation note"]);
        restored[0].Role.ShouldBe(ChatRole.User);
        restored[1].Role.ShouldBe(ChatRole.System);
    }

    [Test]
    public async Task SameAuthorContinuationReusesIdRestoresHistoryAndOverwritesInPlace()
    {
        var sourceKey = new SessionKey(42, "abc123");
        var active = new ActiveSessionRegistry();
        active.TryClaim(sourceKey).ShouldBeTrue(); // processor claims source before invoke

        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        store.UpdateContinuationAsync(
                Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var client = new CapturingClient("continued answer", onCall: () =>
            active.IsActive(sourceKey).ShouldBeTrue());
        var sandbox = Substitute.For<ISandbox>();
        sandbox.InitializeAsync(
                Arg.Any<string>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult<SandboxMetadata>(null!));

        var assistant = CreateAssistant(client, sandbox, store, active);
        var context = new ChatAssistantContext
        {
            CallerId = 42,
            CallerName = "alice",
            ChannelId = 7,
            GuildId = 9,
            Messages = [new ChatMessage(ChatRole.User, "follow-up reply")],
            Continuation = new SessionContinuation
            {
                SourceKey = sourceKey,
                RunKey = sourceKey,
                OriginalCreatedOn = OriginalCreatedOn,
                RestoredMessages =
                [
                    new ChatMessage(ChatRole.User, "old question"),
                    new ChatMessage(ChatRole.Assistant, "old answer")
                ]
            }
        };

        var response = await assistant.Invoke(context, CancellationToken.None);

        response.SessionId.ShouldBe("abc123");
        var overview = context.Overview.ShouldNotBeNull();
        overview.SessionId.ShouldBe("abc123");
        overview.OverwriteExistingFile.ShouldBeTrue();
        overview.SourceSessionId.ShouldBeNull();
        overview.CallerId.ShouldBe(42UL);
        active.IsActive(sourceKey).ShouldBeFalse();

        // Current system prompt first, restored conversation, then the new user turn.
        client.RequestMessages.Select(message => message.Role).ShouldBe(
        [
            ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User
        ]);
        client.RequestMessages[0].Text.ShouldBe("You are a test assistant.");
        client.RequestMessages[1].Text.ShouldBe("old question");
        client.RequestMessages[2].Text.ShouldBe("old answer");
        client.RequestMessages[3].Text.ShouldContain("follow-up reply");

        await store.Received(1).UpdateContinuationAsync(
            42, "abc123", Arg.Any<string>(), OriginalCreatedOn, Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default!, default, default);

        var data = (string)store.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(ISessionHistoryStore.UpdateContinuationAsync))
            .GetArguments()[2]!;
        SessionHistorySerializer.TryDeserialize(data, out var restoredData).ShouldBeTrue();
        restoredData.Select(message => message.Text).ShouldBe(
            ["You are a test assistant.", "old question", "old answer", "follow-up reply", "continued answer"]);

        await sandbox.Received(1).InitializeAsync(
            "42-abc123", 42, Arg.Any<CancellationToken>(), null);
    }

    [Test]
    public async Task CrossUserContinuationMintsNewIdForksWorkAndKeepsSourceRow()
    {
        var sourceKey = new SessionKey(41, "abc123");
        var active = new ActiveSessionRegistry();
        active.TryClaim(sourceKey).ShouldBeTrue();
        IReadOnlyCollection<SessionKey> duringCall = [];
        SessionKey? mintedKey = null;

        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        store.SaveAsync(
                Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var client = new CapturingClient("bob answer", onCall: () =>
        {
            duringCall = active.ActiveKeys;
        });
        var sandbox = Substitute.For<ISandbox>();
        sandbox.InitializeAsync(
                Arg.Any<string>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult<SandboxMetadata>(null!));

        var assistant = CreateAssistant(client, sandbox, store, active);
        var context = new ChatAssistantContext
        {
            CallerId = 42,
            CallerName = "bob",
            ChannelId = 7,
            GuildId = 9,
            Messages = [new ChatMessage(ChatRole.User, "bob's reply")],
            Continuation = new SessionContinuation
            {
                SourceKey = sourceKey,
                RunKey = null,
                OriginalCreatedOn = OriginalCreatedOn,
                RestoredMessages =
                [
                    new ChatMessage(ChatRole.User, "alice question"),
                    new ChatMessage(ChatRole.Assistant, "alice answer")
                ],
                ForkFromSessionId = "41-abc123"
            }
        };

        var response = await assistant.Invoke(context, CancellationToken.None);

        response.SessionId.ShouldNotBeNull();
        response.SessionId!.Length.ShouldBe(SessionIds.Length);
        response.SessionId.ShouldNotBe("abc123");
        mintedKey = new SessionKey(42, response.SessionId);

        var overview = context.Overview.ShouldNotBeNull();
        overview.SessionId.ShouldBe(response.SessionId);
        overview.CallerId.ShouldBe(42UL);
        overview.OverwriteExistingFile.ShouldBeFalse();
        overview.SourceSessionId.ShouldBe("41-abc123");
        overview.StartedUtc.ShouldBe(overview.StartedUtc);

        duringCall.ShouldContain(sourceKey);
        duringCall.ShouldContain(mintedKey.Value);
        active.IsActive(sourceKey).ShouldBeFalse();
        active.IsActive(mintedKey.Value).ShouldBeFalse();
        active.ActiveKeys.ShouldBeEmpty();

        client.RequestMessages.Select(message => message.Role).ShouldBe(
        [
            ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User
        ]);
        client.RequestMessages[0].Text.ShouldBe("You are a test assistant.");
        client.RequestMessages[3].Text.ShouldContain("bob's reply");

        await store.Received(1).SaveAsync(
            42, response.SessionId, Arg.Any<string>(), overview.StartedUtc,
            Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs()
            .UpdateContinuationAsync(default, default!, default!, default, default);

        await sandbox.Received(1).InitializeAsync(
            $"42-{response.SessionId}", 42, Arg.Any<CancellationToken>(), "41-abc123");
    }

    [Test]
    public async Task FreshRunClaimsKeyForTheRunAndAlignsCreatedUtcWithStartTime()
    {
        var active = new ActiveSessionRegistry();
        IReadOnlyCollection<SessionKey> duringCall = [];
        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        store.SaveAsync(
                Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        var client = new CapturingClient("hi", onCall: () => duringCall = active.ActiveKeys);
        var sandbox = Substitute.For<ISandbox>();
        sandbox.InitializeAsync(
                Arg.Any<string>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult<SandboxMetadata>(null!));
        var assistant = CreateAssistant(client, sandbox, store, active);
        var context = new ChatAssistantContext
        {
            CallerId = 42,
            CallerName = "alice",
            ChannelId = 7,
            GuildId = 9,
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        };

        var response = await assistant.Invoke(context, CancellationToken.None);

        var key = new SessionKey(42, response.SessionId!);
        duringCall.ShouldContain(key);
        active.ActiveKeys.ShouldBeEmpty();
        var overview = context.Overview.ShouldNotBeNull();
        overview.OverwriteExistingFile.ShouldBeFalse();
        overview.SourceSessionId.ShouldBeNull();
        await store.Received(1).SaveAsync(
            42, response.SessionId, Arg.Any<string>(), overview.StartedUtc,
            Arg.Any<CancellationToken>());
        await sandbox.Received(1).InitializeAsync(
            $"42-{response.SessionId}", 42, Arg.Any<CancellationToken>(), null);
    }

    [Test]
    public async Task ClaimIsReleasedOnFailureAndCancellation()
    {
        foreach (var exception in new Exception[] { new InvalidOperationException("boom"), new OperationCanceledException() })
        {
            var active = new ActiveSessionRegistry();
            var store = Substitute.For<ISessionHistoryStore>();
            store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(false));
            var client = new ThrowingClient(exception);
            var sandbox = Substitute.For<ISandbox>();
            sandbox.InitializeAsync(
                    Arg.Any<string>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
                .Returns(Task.FromResult<SandboxMetadata>(null!));
            var assistant = CreateAssistant(client, sandbox, store, active);
            var context = new ChatAssistantContext
            {
                CallerId = 42,
                CallerName = "alice",
                ChannelId = 7,
                GuildId = 9,
                Messages = [new ChatMessage(ChatRole.User, "hello")]
            };

            await Should.ThrowAsync<Exception>(() => assistant.Invoke(context, CancellationToken.None));

            active.ActiveKeys.ShouldBeEmpty();
        }
    }


    [Test]
    public void StoredHistoryToleratesJsonbReorderedTypeDiscriminator()
    {
        var original = new[]
        {
            new ChatMessage(ChatRole.System, "prompt"),
            new ChatMessage(ChatRole.User, [new TextContent("hello")]),
            new ChatMessage(ChatRole.Assistant, "hi")
        };
        var serialized = SessionHistorySerializer.Serialize(original);
        var node = JsonNode.Parse(serialized)!;
        ReorderTypeLast(node);

        SessionHistorySerializer.TryDeserialize(node.ToJsonString(), out var restored).ShouldBeTrue();
        restored.Select(message => message.Role).ShouldBe([ChatRole.System, ChatRole.User, ChatRole.Assistant]);
        restored[1].Text.ShouldBe("hello");
    }

    private static void ReorderTypeLast(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue("$type", out var type))
            {
                obj.Remove("$type");
                obj["$type"] = type?.DeepClone();
            }
            foreach (var pair in obj.ToList())
                ReorderTypeLast(pair.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
                ReorderTypeLast(item);
        }
    }

    private static ChatAssistant CreateAssistant(
        IChatClient client,
        ISandbox sandbox,
        ISessionHistoryStore store,
        ActiveSessionRegistry active)
    {
        var configuration = new StubInteractionConfiguration().With(Settings);
        configuration.SetScope(new InteractionScope(null, 7, 42));

        var factory = Substitute.For<IAiAgentFactory>();
        factory.CreateChatClient(Arg.Any<AiSettings>()).Returns(client);
        factory.BuildTools(Arg.Any<AgentRun>(), Arg.Any<ulong>()).Returns([]);

        var prompt = Substitute.For<IPromptProvider>();
        prompt.RenderAsync(Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("You are a test assistant."));

        var mcp = Substitute.For<IMcpToolProvider>();
        mcp.ResolveAsync(Arg.Any<AiSettings>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(McpToolLease.Empty));

        return new ChatAssistant(
            new ContextAccessor(),
            configuration,
            Options.Create(new SandboxOptions { Enabled = true }),
            NullLogger<ChatAssistant>.Instance,
            prompt,
            sandbox,
            factory,
            store,
            mcp,
            new SteeringRegistry(),
            new ImageInbox(),
            active);
    }

    private sealed class CapturingClient(string answer, Action? onCall = null) : IChatClient
    {
        public List<ChatMessage> RequestMessages { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            onCall?.Invoke();
            RequestMessages.Clear();
            RequestMessages.AddRange(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            onCall?.Invoke();
            RequestMessages.Clear();
            RequestMessages.AddRange(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, answer);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingClient(Exception exception) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw exception;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
