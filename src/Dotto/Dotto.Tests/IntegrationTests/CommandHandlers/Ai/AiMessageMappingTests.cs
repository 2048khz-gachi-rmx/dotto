using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Sandbox;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Dotto.Discord.CommandHandlers.Ai;
using Dotto.Tests.Mocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetCord;
using NetCord.Gateway;
using NetCord.JsonModels;
using NetCord.Rest;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.CommandHandlers.Ai;

public class AiMessageMappingTests : TestDatabaseFixtureBase
{
    private static readonly GatewayClient Gateway =
        new(new BotToken("ODAzMzc3MjcwODc4MTA5NzI2.tHis.IS.not.A.ReAl.tOkeN"));

    private AiCommandHandler CreateHandler(
        ISessionMessageStore? messageStore = null,
        ILogger<AiCommandHandler>? logger = null) =>
        new(
            chatAssistant: null!,
            sandbox: Substitute.For<ISandbox>(),
            gateway: Gateway,
            interactionConfiguration: Substitute.For<IInteractionConfiguration>(),
            dbContext: DbContext,
            dateTimeProvider: TestDateTimeProvider,
            overviewWriter: Substitute.For<ISessionOverviewWriter>(),
            logger: logger ?? NullLogger<AiCommandHandler>.Instance,
            imageLoader: new NullTriggeringImageLoader(),
            messageStore: messageStore);

    private static RestMessage Message(ulong id) => new(new JsonMessage
    {
        Id = id,
        ChannelId = 7,
        Author = new JsonUser { Id = 999, Username = "dotto" },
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
    }, client: null!);

    [Test]
    public async Task LogUploadedMedia_RecordsMappingEvenWithoutAttachments()
    {
        var store = new SessionMessageStore(DbContext, NullLogger<SessionMessageStore>.Instance);
        var handler = CreateHandler(store);

        await handler.LogUploadedMedia(
            Message(9001),
            new ChatAssistantResponse { Response = "answer", SessionId = "abc123" },
            invokerUserId: 41);

        var mapping = await store.FindAsync(9001);
        mapping.ShouldNotBeNull();
        mapping!.TranscriptOwnerId.ShouldBe(41UL);
        mapping.TranscriptSessionId.ShouldBe("abc123");
    }

    [Test]
    public async Task LogUploadedMedia_DoesNotMapARunWithNoSessionId()
    {
        var store = new SessionMessageStore(DbContext, NullLogger<SessionMessageStore>.Instance);
        var handler = CreateHandler(store);

        await handler.LogUploadedMedia(
            Message(9002),
            new ChatAssistantResponse { Response = "failed before session" },
            invokerUserId: 41);

        (await DbContext.AiSessionMessages.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task MappingFailureIsBestEffortLoggedAndNeverFailsDelivery()
    {
        var failing = Substitute.For<ISessionMessageStore>();
        failing.RecordAsync(default, default, default!, default)
            .ReturnsForAnyArgs<Task>(_ => Task.FromException(new InvalidOperationException("mapping db down")));
        var logger = new RecordingLogger();
        var handler = CreateHandler(failing, logger);

        await Should.NotThrowAsync(() => handler.LogUploadedMedia(
            Message(9003),
            new ChatAssistantResponse { Response = "delivered", SessionId = "abc123" },
            invokerUserId: 41));

        logger.Warnings.ShouldContain(message => message.Contains("Could not record AI message"));
    }

    private sealed class RecordingLogger : ILogger<AiCommandHandler>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
