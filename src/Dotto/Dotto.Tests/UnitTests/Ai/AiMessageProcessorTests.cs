using System.Collections.Concurrent;
using System.Reflection;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Dotto.Discord.CommandHandlers.Ai;
using Dotto.Discord.Commands.Ai;
using Dotto.Discord.Services;
using Dotto.Tests.Mocks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetCord;
using NetCord.Gateway;
using NetCord.JsonModels;
using NetCord.Rest;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class AiMessageProcessorTests
{
    private const ulong ChannelId = 7;
    private const ulong GuildId = 9;
    private const ulong AliceId = 41;
    private const ulong BobId = 42;

    private static readonly GatewayClient Gateway =
        new(new BotToken("ODAzMzc3MjcwODc4MTA5NzI2.tHis.IS.not.A.ReAl.tOkeN"));

    private static readonly RestClient Rest =
        new(new BotToken("ODAzMzc3MjcwODc4MTA5NzI2.tHis.IS.not.A.ReAl.tOkeN"));

    private static readonly AiSettings Settings = new()
    {
        BaseUrl = new Uri("http://localhost:1234"),
        ApiKey = "test-key",
        AssistantModel = "test-model",
        ChatAssistant = new ChatAssistantSettings
        {
            MaxTurns = 10,
            MaxAttachments = 10,
            TranscriptTurns = 0
        }
    };

    private static readonly DateTime OriginalCreatedOn =
        new(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc);

    [Test]
    public async Task ReplyToMappedAnswerStartsSameAuthorContinuationAndIsNotSteered()
    {
        var h = new Harness();
        var source = new SessionKey(AliceId, "abc123");
        h.Map(source, "old question", "old answer");
        var steeringQueue = new SteeringQueue();
        using var registration = h.Steering.Register(ChannelId, steeringQueue);
        ChatAssistantContext? captured = null;
        h.Handler = async (context, _) =>
        {
            captured = context;
            return Response("continued answer", "abc123");
        };

        await h.Processor.HandleAsync(Reply(
            authorId: AliceId, content: "follow up", referenceId: 500));

        captured.ShouldNotBeNull();
        captured!.Continuation.ShouldNotBeNull();
        captured.Continuation!.SourceKey.ShouldBe(source);
        captured.Continuation.RunKey.ShouldBe(source);
        captured.Continuation.OriginalCreatedOn.ShouldBe(OriginalCreatedOn);
        captured.Continuation.ForkFromSessionId.ShouldBeNull();
        captured.Continuation.RestoredMessages.Select(message => message.Text).ShouldBe(
            ["old question", "old answer"]);
        captured.Messages.ShouldHaveSingleItem();
        captured.Messages[0].Text.ShouldContain("follow up");

        h.Processor.Posts.ShouldHaveSingleItem();
        h.Processor.Posts[0].Properties.Content.ShouldContain("thinking");
        var edit = h.Processor.Edits.Last();
        edit.Options!.Content!.ShouldContain("continued answer");
        edit.Options.Content.ShouldContain("abc123");

        var mapping = await h.Messages.FindAsync(h.Processor.LastSentMessageId);
        mapping.ShouldNotBeNull();
        mapping!.TranscriptOwnerId.ShouldBe(AliceId);
        mapping.TranscriptSessionId.ShouldBe("abc123");
        steeringQueue.Count.ShouldBe(0);
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task ReplyToMappedAnswerStartsCrossUserContinuationWithForkFrom()
    {
        var h = new Harness();
        var source = new SessionKey(AliceId, "abc123");
        h.Map(source, "alice question", "alice answer");
        ChatAssistantContext? captured = null;
        h.Handler = (context, _) =>
        {
            captured = context;
            return Task.FromResult(Response("bob continuation", "new123"));
        };

        await h.Processor.HandleAsync(Reply(
            authorId: BobId, content: "bob reply", referenceId: 500));

        captured.ShouldNotBeNull();
        captured!.CallerId.ShouldBe(BobId);
        captured.Continuation.ShouldNotBeNull();
        captured.Continuation!.SourceKey.ShouldBe(source);
        captured.Continuation.RunKey.ShouldBeNull();
        captured.Continuation.ForkFromSessionId.ShouldBe("41-abc123");
        captured.Continuation.RestoredMessages.Select(message => message.Text).ShouldBe(
            ["alice question", "alice answer"]);

        var mapping = await h.Messages.FindAsync(h.Processor.LastSentMessageId);
        mapping!.TranscriptOwnerId.ShouldBe(BobId);
        mapping.TranscriptSessionId.ShouldBe("new123");
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task PinOrCrosspostReferenceIsNotAContinuation()
    {
        var h = new Harness();
        var steeringQueue = new SteeringQueue();
        using var registration = h.Steering.Register(ChannelId, steeringQueue);
        await h.Processor.HandleAsync(Message(
            id: 600, authorId: AliceId, content: "look at this",
            type: MessageType.Default, referenceId: 500, referenceType: MessageReferenceType.Reply));

        h.Processor.Posts.ShouldBeEmpty();
        h.Invoked.ShouldBe(0);
        steeringQueue.Count.ShouldBe(1);
    }

    [Test]
    public async Task BotsInteractionsAndEmptyRepliesDoNotContinue()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "bot reply", referenceId: 500, isBot: true));
        await h.Processor.HandleAsync(Reply(
            authorId: AliceId, content: "interaction reply", referenceId: 500, isInteraction: true));
        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "   ", referenceId: 500));
        await h.Processor.HandleAsync(Reply(
            authorId: AliceId, content: "no mapping", referenceId: 999));

        h.Processor.Posts.ShouldBeEmpty();
        h.Invoked.ShouldBe(0);
    }

    [Test]
    public async Task TextFreeNonImageAttachmentReplyUsesPlaceholderNamingTheAttachment()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        ChatAssistantContext? captured = null;
        h.Handler = (context, _) =>
        {
            captured = context;
            return Task.FromResult(Response("got the file", "abc123"));
        };

        await h.Processor.HandleAsync(Reply(
            authorId: AliceId,
            content: "",
            referenceId: 500,
            attachments: [new JsonAttachment
            {
                Id = 777,
                FileName = "report.pdf",
                ContentType = "application/pdf",
                Size = 12,
                Url = "https://cdn.example/report.pdf",
                ProxyUrl = "https://proxy.example/report.pdf"
            }]));

        h.Invoked.ShouldBe(1);
        captured.ShouldNotBeNull();
        captured!.Messages[0].Text.ShouldContain("report.pdf");
    }

    [Test]
    public async Task MissingOrUnreadableHistoryLeavesNoPlaceholderAndNoSteer()
    {
        var h = new Harness();
        h.Messages.Record(500, AliceId, "abc123");
        h.History = null;
        var steeringQueue = new SteeringQueue();
        using var registration = h.Steering.Register(ChannelId, steeringQueue);

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "continue", referenceId: 500));

        h.Invoked.ShouldBe(0);
        h.Processor.Posts.ShouldBeEmpty();
        h.Processor.Deleted.ShouldBeEmpty();
        steeringQueue.Count.ShouldBe(0);
        h.Active.ActiveKeys.ShouldBeEmpty();

        // Unreadable JSON behaves the same way.
        h.Messages.Record(501, AliceId, "abc123");
        h.History = new StoredSessionHistory(AliceId, "abc123", "not-json", OriginalCreatedOn);
        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "continue", referenceId: 501));
        h.Processor.Posts.ShouldBeEmpty();
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task ActiveSourceRunRoutesReplyToSteeringOrNoOpsWhenDisabled()
    {
        var h = new Harness();
        var source = new SessionKey(AliceId, "abc123");
        h.Map(source, "q", "a");
        h.Active.TryClaim(source).ShouldBeTrue();

        var steeringQueue = new SteeringQueue();
        using (h.Steering.Register(ChannelId, steeringQueue))
        {
            await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "steer me", referenceId: 500));
            steeringQueue.Count.ShouldBe(1);
        }
        h.Invoked.ShouldBe(0);
        h.Processor.Posts.ShouldBeEmpty();

        // Steering disabled: no active run in the channel -> the reply is a no-op.
        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "no queue", referenceId: 500));
        h.Invoked.ShouldBe(0);
        h.Processor.Posts.ShouldBeEmpty();
        h.Active.IsActive(source).ShouldBeTrue();
        h.Active.Release(source);
    }

    [Test]
    public async Task ConcurrentRepliesStartAtMostOneContinuation()
    {
        var h = new Harness();
        var source = new SessionKey(AliceId, "abc123");
        h.Map(source, "q", "a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Handler = async (_, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return Response("done", "abc123");
        };

        var first = h.Processor.HandleAsync(Reply(
            authorId: AliceId, content: "first reply", referenceId: 500, messageId: 601)).AsTask();
        await entered.Task;
        var second = h.Processor.HandleAsync(Reply(
            authorId: AliceId, content: "second reply", referenceId: 500, messageId: 602)).AsTask();
        await second;

        calls.ShouldBe(1);
        h.Processor.Posts.Count.ShouldBe(1);

        release.SetResult();
        await first;

        calls.ShouldBe(1);
        h.Processor.LastSentMessageId.ShouldNotBe(0UL);
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task ContinuationTriggerIsNotSteeredIntoAnUnrelatedRun()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        h.Handler = (_, _) => Task.FromResult(Response("answer", "abc123"));
        var unrelated = new SteeringQueue();
        using var registration = h.Steering.Register(ChannelId, unrelated);

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "trigger", referenceId: 500));

        h.Invoked.ShouldBe(1);
        unrelated.Count.ShouldBe(0);
    }

    [Test]
    public async Task HandlerFailureAndCancellationDeletePlaceholderWithoutMapping()
    {
        foreach (var exception in new Exception[] { new InvalidOperationException("boom"), new OperationCanceledException() })
        {
            var h = new Harness();
            h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
            h.Handler = (_, _) => Task.FromException<ChatAssistantResponse>(exception);

            await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "fail", referenceId: 500));

            h.Processor.Posts.Count.ShouldBe(1, exception.GetType().Name);
            h.Processor.Deleted.ShouldContain(h.Processor.Posts[0].Id);
            h.Messages.RecordCalls.ShouldBeEmpty();
            h.Active.ActiveKeys.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task PlaceholderFailureBeforeHandlerReleasesSourceClaimForRetry()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        h.Processor.FailPosts = true;

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "first try", referenceId: 500));

        h.Invoked.ShouldBe(0);
        h.Active.ActiveKeys.ShouldBeEmpty();

        // A retry after the placeholder failure must not be blocked by a leaked claim.
        h.Processor.FailPosts = false;
        h.Handler = (_, _) => Task.FromResult(Response("continued", "abc123"));
        await h.Processor.HandleAsync(Reply(
            authorId: AliceId, content: "second try", referenceId: 500, messageId: 602));

        h.Invoked.ShouldBe(1);
        h.Processor.Edits.Last().Options!.Content!.ShouldContain("continued");
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task EditFailureFallsBackToNewMessageAndMapsTheDeliveredMessage()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        h.Handler = (_, _) => Task.FromResult(Response("fallback answer", "abc123"));
        h.Processor.FailEdits = true;

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "fail edit", referenceId: 500));

        h.Processor.Posts.Count.ShouldBe(2);
        h.Processor.Deleted.ShouldContain(h.Processor.Posts[0].Id);
        var deliveredId = h.Processor.Posts[1].Id;
        var mapping = await h.Messages.FindAsync(deliveredId);
        mapping.ShouldNotBeNull();
        mapping!.TranscriptSessionId.ShouldBe("abc123");
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task OverflowAnswerAttachesTextAndStaysWithinMessageAndAttachmentLimits()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        h.Handler = (_, _) =>
        {
            var response = Response(new string('x', 3000), "abc123");
            for (var i = 0; i < 10; i++)
            {
                response.Attachments.Add(new AgentAttachment(
                    new MemoryStream(new byte[] { 1 }), $"file{i}.bin", 1)
                {
                    DiscordAttachment = new AttachmentProperties($"file{i}.bin", new MemoryStream(new byte[] { 1 }))
                });
            }
            return Task.FromResult(response);
        };

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "long answer", referenceId: 500));

        var edit = h.Processor.Edits.Last();
        edit.Options!.Content!.Length.ShouldBeLessThanOrEqualTo(AgentRunMessage.DiscordMessageLimit);
        var attachments = edit.Options.Attachments!.ToList();
        attachments.Count.ShouldBe(AgentRunMessage.MaxDiscordAttachments);
        attachments.Any(a => a.FileName == AgentRunMessage.OverflowFileName).ShouldBeTrue();
    }

    [Test]
    public async Task MappingFailureDoesNotFailDeliveryAndIsLogged()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        h.Messages.RecordException = new InvalidOperationException("mapping db down");
        h.Handler = (_, _) => Task.FromResult(Response("answer survives", "abc123"));

        await Should.NotThrowAsync(() =>
            h.Processor.HandleAsync(Reply(authorId: AliceId, content: "hi", referenceId: 500)).AsTask());

        h.Processor.Edits.Last().Options!.Content!.ShouldContain("answer survives");
        h.HandlerLogger.Entries.ShouldContain(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("Could not record AI message"));
    }

    [Test]
    public async Task FastReplyToAContinuationAnswerStartsTheNextContinuation()
    {
        var h = new Harness();
        h.Map(new SessionKey(AliceId, "abc123"), "q", "a");
        h.Handler = (context, _) => Task.FromResult<ChatAssistantResponse>(
            context.CallerId == AliceId ? Response("one", "abc123") : Response("two", "bob123"));
        h.HistoryStore.LoadAsync(BobId, "bob123", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<StoredSessionHistory?>(
                new StoredSessionHistory(BobId, "bob123", HistoryData("bq", "ba"), OriginalCreatedOn)));

        await h.Processor.HandleAsync(Reply(authorId: AliceId, content: "first", referenceId: 500));
        var firstAnswerId = h.Processor.LastSentMessageId;
        var mapping = await h.Messages.FindAsync(firstAnswerId);
        mapping.ShouldNotBeNull();

        // A reply to the continuation answer runs as Bob's own continuation.
        h.Processor.MapAnswer(firstAnswerId, new SessionMessageMapping(AliceId, "abc123"));
        await h.Processor.HandleAsync(Reply(
            authorId: BobId, content: "fast reply", referenceId: firstAnswerId));

        h.Invoked.ShouldBe(2);
        h.Processor.Posts.Count.ShouldBe(2);
        h.Active.ActiveKeys.ShouldBeEmpty();
    }

    private static ChatAssistantResponse Response(string answer, string sessionId) => new()
    {
        Response = answer,
        SessionId = sessionId,
        Duration = TimeSpan.FromMilliseconds(250)
    };

    private static string HistoryData(params string[] texts)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "stored system prompt")
        };
        foreach (var text in texts)
            messages.Add(new ChatMessage(text.StartsWith("a", StringComparison.Ordinal) && text.Length == 2 ? ChatRole.Assistant : ChatRole.User, text));
        // Use recognizable roles for the observed restored text sequence.
        messages[1] = new ChatMessage(ChatRole.User, texts[0]);
        if (texts.Length > 1)
            messages[2] = new ChatMessage(ChatRole.Assistant, texts[1]);
        return Dotto.Ai.Agents.Base.SessionHistorySerializer.Serialize(messages);
    }

    private static Message Reply(
        ulong authorId,
        string content,
        ulong referenceId,
        ulong messageId = 601,
        bool isBot = false,
        bool isInteraction = false,
        JsonAttachment[]? attachments = null) =>
        Message(
            id: messageId,
            authorId: authorId,
            content: content,
            type: MessageType.Reply,
            referenceId: referenceId,
            referenceType: MessageReferenceType.Reply,
            isBot: isBot,
            isInteraction: isInteraction,
            attachments: attachments);

    private static Message Message(
        ulong id,
        ulong authorId,
        string content,
        MessageType type,
        ulong? referenceId,
        MessageReferenceType referenceType,
        bool isBot = false,
        bool isInteraction = false,
        JsonAttachment[]? attachments = null)
    {
        var author = new JsonUser
        {
            Id = authorId,
            Username = authorId == AliceId ? "alice" : "bob",
            IsBot = isBot
        };
        var json = new JsonMessage
        {
            Id = id,
            ChannelId = ChannelId,
            GuildId = GuildId,
            Content = content,
            Type = type,
            Author = author,
            Attachments = attachments ?? [],
            Embeds = [],
            MentionedUsers = [],
            MentionedRoleIds = [],
            MentionedChannels = [],
            Reactions = [],
            Stickers = [],
            Components = [],
            MessageSnapshots = [],
            MessageReference = referenceId is null
                ? null
                : new JsonMessageReference { Type = referenceType, MessageId = referenceId }
        };
        if (isInteraction)
        {
            json.InteractionMetadata = new JsonMessageInteractionMetadata
            {
                Type = InteractionType.ApplicationCommand,
                User = author,
                AuthorizingIntegrationOwners = new Dictionary<ApplicationIntegrationType, ulong>()
            };
        }

        return new Message(json, guild: null, channel: null, client: Rest);
    }

    private sealed class FakeMessageStore : ISessionMessageStore
    {
        private readonly ConcurrentDictionary<ulong, SessionMessageMapping> _map = new();

        public Exception? RecordException { get; set; }

        public List<ulong> RecordCalls { get; } = [];

        public IReadOnlyDictionary<ulong, SessionMessageMapping> Mappings => _map;

        public void Record(ulong messageId, ulong ownerId, string sessionId) =>
            _map[messageId] = new SessionMessageMapping(ownerId, sessionId);

        public Task RecordAsync(
            ulong messageId,
            ulong transcriptOwnerId,
            string transcriptSessionId,
            CancellationToken ct = default)
        {
            RecordCalls.Add(messageId);
            if (RecordException is { } exception)
                return Task.FromException(exception);
            _map[messageId] = new SessionMessageMapping(transcriptOwnerId, transcriptSessionId);
            return Task.CompletedTask;
        }

        public Task<SessionMessageMapping?> FindAsync(ulong messageId, CancellationToken ct = default) =>
            Task.FromResult(_map.TryGetValue(messageId, out var mapping) ? mapping : null);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeSandbox : ISandbox
    {
        public SandboxMetadata Metadata => throw new NotSupportedException();
        public ISandboxContainer? Container => null;
        public Task<SandboxMetadata> InitializeAsync(
            string sessionId, ulong callerId, CancellationToken ct, string? forkFromSessionId = null) =>
            throw new NotSupportedException();
        public Task<ISandboxContainer> EnsureStartedAsync(CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestableHandler(
        FakeSandbox sandbox,
        IInteractionConfiguration config,
        ISessionMessageStore messages,
        RecordingLogger<AiCommandHandler> logger,
        Func<ChatAssistantContext, CancellationToken, Task<ChatAssistantResponse>> invoke)
        : AiCommandHandler(
            chatAssistant: null!,
            sandbox: sandbox,
            gateway: Gateway,
            interactionConfiguration: config,
            dbContext: null!,
            dateTimeProvider: null!,
            overviewWriter: Substitute.For<ISessionOverviewWriter>(),
            logger: logger,
            imageLoader: new NullTriggeringImageLoader(),
            messageStore: messages)
    {
        internal override ulong? SelfUserId => 999;

        internal override Task<ChatAssistantResponse> InvokeAssistant(
            ChatAssistantContext context, CancellationToken ct) => invoke(context, ct);
    }

    private sealed class TestableProcessor(
        SteeringRegistry steering,
        ActiveSessionRegistry active,
        ISessionMessageStore messages,
        ISessionHistoryStore history,
        AiCommandHandler handler,
        IInteractionConfiguration config,
        ILogger<AiMessageProcessor> logger)
        : AiMessageProcessor(
            steering, active, messages, history, handler, config, Rest, logger)
    {
        private ulong _nextId = 1000;

        public List<(ulong Id, MessageProperties Properties)> Posts { get; } = [];
        public List<(ulong Id, Action<MessageOptions> Action, MessageOptions? Options)> Edits { get; } = [];
        public List<ulong> Deleted { get; } = [];
        public bool FailEdits { get; set; }
        public bool FailPosts { get; set; }
        public ulong LastSentMessageId => Edits.Count > 0
            ? Edits[^1].Id
            : Posts.Count > 0 ? Posts[^1].Id : 0;

        internal override Task<RestMessage> PostMessageAsync(ulong channelId, MessageProperties properties)
        {
            if (FailPosts)
                return Task.FromException<RestMessage>(new InvalidOperationException("post failed"));
            var id = _nextId++;
            Posts.Add((id, properties));
            return Task.FromResult(FakeMessage(id, channelId));
        }

        internal override Task<RestMessage> EditMessageAsync(RestMessage message, Action<MessageOptions> options)
        {
            if (FailEdits)
                return Task.FromException<RestMessage>(new InvalidOperationException("edit failed"));
            var opts = (MessageOptions)Activator.CreateInstance(
                typeof(MessageOptions), nonPublic: true)!;
            options(opts);
            Edits.Add((message.Id, options, opts));
            return Task.FromResult(FakeMessage(message.Id, message.ChannelId));
        }

        internal override Task DeleteMessageAsync(RestMessage message)
        {
            Deleted.Add(message.Id);
            return Task.CompletedTask;
        }

        public void MapAnswer(ulong id, SessionMessageMapping mapping) =>
            ((FakeMessageStore)messages).Record(id, mapping.TranscriptOwnerId, mapping.TranscriptSessionId);
    }

    private sealed class LooseInteractionConfiguration(AiSettings settings) : IInteractionConfiguration
    {
        public InteractionScope? CurrentScope { get; private set; }

        public void SetScope(InteractionScope scope) => CurrentScope = scope;

        public Task<IConfiguration> BuildAsync(InteractionScope scope, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IConfiguration> BuildCurrentAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<T> GetAsync<T>(InteractionScope scope, CancellationToken ct = default) where T : class =>
            Task.FromResult((T)(object)settings);

        public Task<T> GetCurrentAsync<T>(CancellationToken ct = default) where T : class =>
            Task.FromResult((T)(object)settings);
    }

    private sealed class Harness
    {
        public SteeringRegistry Steering { get; } = new();
        public ActiveSessionRegistry Active { get; } = new();
        public FakeMessageStore Messages { get; } = new();
        public RecordingLogger<AiMessageProcessor> Logger { get; } = new();
        public RecordingLogger<AiCommandHandler> HandlerLogger { get; } = new();
        public IInteractionConfiguration Config { get; } = new LooseInteractionConfiguration(Settings);
        public ISessionHistoryStore HistoryStore { get; } = Substitute.For<ISessionHistoryStore>();
        public StoredSessionHistory? History { get; set; }
        public int Invoked { get; private set; }
        public Func<ChatAssistantContext, CancellationToken, Task<ChatAssistantResponse>> Handler { get; set; }
        public TestableProcessor Processor { get; }

        public Harness()
        {
            Handler = (_, _) => Task.FromResult(Response("default answer", "abc123"));
            HistoryStore.LoadAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(History));
            var handler = new TestableHandler(
                new FakeSandbox(), Config, Messages, HandlerLogger, async (context, ct) =>
                {
                    Invoked++;
                    try
                    {
                        return await Handler(context, ct);
                    }
                    finally
                    {
                        if (context.Continuation is { } continuation)
                            Active.Release(continuation.SourceKey);
                    }
                });
            Processor = new TestableProcessor(
                Steering, Active, Messages, HistoryStore, handler, Config, Logger);
        }

        public void Map(SessionKey key, params string[] restoredTexts)
        {
            Messages.Record(500, key.OwnerId, key.SessionId);
            History = new StoredSessionHistory(
                key.OwnerId, key.SessionId, HistoryData(restoredTexts), OriginalCreatedOn);
        }
    }

    private static RestMessage FakeMessage(ulong id, ulong channelId)
    {
        var json = new JsonMessage
        {
            Id = id,
            ChannelId = channelId,
            GuildId = GuildId,
            Author = new JsonUser { Id = 999, Username = "dotto", IsBot = true },
            Content = "answer",
            Attachments = [],
            Embeds = [],
            MentionedUsers = [],
            MentionedRoleIds = [],
            MentionedChannels = [],
            Reactions = [],
            Stickers = [],
            Components = [],
            MessageSnapshots = []
        };
        return new RestMessage(json, Rest);
    }
}
