using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Application.Configuration;
using Dotto.Discord.CommandHandlers.Ai;
using Dotto.Tests.Mocks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NetCord;
using NetCord.Gateway;
using NetCord.JsonModels;
using NetCord.Rest;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class AiCommandHandlerContinuationTests
{
    private const long DiscordLimit = 10 << 20;

    private static readonly GatewayClient Gateway =
        new(new BotToken("ODAzMzc3MjcwODc4MTA5NzI2.tHis.IS.not.A.ReAl.tOkeN"));

    private static readonly AiSettings Settings = new()
    {
        BaseUrl = new Uri("http://localhost:1234"),
        ApiKey = "test-key",
        AssistantModel = "test-model",
        ChatAssistant = new ChatAssistantSettings()
    };

    private static RestMessage Message(ulong id, string content) => new(new JsonMessage
    {
        Id = id,
        ChannelId = 7,
        GuildId = 9,
        Content = content,
        Author = new JsonUser { Id = 100, Username = "someone" },
        Attachments = [],
        Embeds = [],
        MentionedUsers = [],
        MentionedRoleIds = [],
        MentionedChannels = [],
        Components = [],
        Stickers = [],
        Reactions = [],
        MessageSnapshots = []
    }, client: null!);

    private sealed class TestableHandler(
        Func<ChatAssistantContext, CancellationToken, Task<ChatAssistantResponse>> invoke)
        : AiCommandHandler(
            chatAssistant: null!,
            sandbox: Substitute.For<ISandbox>(),
            gateway: Gateway,
            interactionConfiguration: Configuration(),
            dbContext: null!,
            dateTimeProvider: null!,
            overviewWriter: Substitute.For<ISessionOverviewWriter>(),
            logger: NullLogger<AiCommandHandler>.Instance,
            imageLoader: new NullTriggeringImageLoader())
    {
        internal override ulong? SelfUserId => 999;

        internal override Task<ChatAssistantResponse> InvokeAssistant(
            ChatAssistantContext context, CancellationToken ct) => invoke(context, ct);

        private static StubInteractionConfiguration Configuration()
        {
            var config = new StubInteractionConfiguration().With(Settings);
            config.SetScope(new InteractionScope(9, 7, 41));
            return config;
        }
    }

    [Test]
    public async Task ContinuationSkipsChannelHistoryAndPassesTheDescriptor()
    {
        ChatAssistantContext? captured = null;
        var continuation = new SessionContinuation
        {
            SourceKey = new SessionKey(41, "abc123"),
            RunKey = new SessionKey(41, "abc123"),
            OriginalCreatedOn = new DateTime(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc),
            RestoredMessages =
            [
                new ChatMessage(ChatRole.User, "old question"),
                new ChatMessage(ChatRole.Assistant, "old answer")
            ]
        };
        var handler = new TestableHandler((context, _) =>
        {
            captured = context;
            return Task.FromResult(new ChatAssistantResponse
            {
                Response = "continued",
                SessionId = "abc123",
                Duration = TimeSpan.FromSeconds(1)
            });
        });

        var response = await handler.Invoke(
            "new reply",
            callerId: 41,
            callerName: "alice",
            channelId: 7,
            guildId: 9,
            discordUploadLimit: DiscordLimit,
            messages: [Message(555, "unrelated channel chatter"), Message(556, "more chatter")],
            continuation: continuation);

        response.Response.ShouldBe("continued");
        captured.ShouldNotBeNull();
        captured!.Continuation.ShouldBeSameAs(continuation);
        captured.Messages.Count.ShouldBe(1);
        captured.Messages[0].Role.ShouldBe(ChatRole.User);
        captured.Messages[0].Text.ShouldContain("new reply");
        captured.Messages[0].Text.ShouldNotContain("unrelated channel chatter");
    }

    [Test]
    public async Task FreshInvocationStillBuildsHistoryFromChannelMessages()
    {
        ChatAssistantContext? captured = null;
        var handler = new TestableHandler((context, _) =>
        {
            captured = context;
            return Task.FromResult(new ChatAssistantResponse { Response = "ok", SessionId = "zzz" });
        });

        await handler.Invoke(
            "hello",
            callerId: 41,
            callerName: "alice",
            channelId: 7,
            guildId: 9,
            discordUploadLimit: DiscordLimit,
            messages: [Message(555, "unrelated channel chatter")]);

        captured.ShouldNotBeNull();
        captured!.Continuation.ShouldBeNull();
        captured.Messages.Count.ShouldBe(2);
        captured.Messages.Any(message => message.Text.Contains("unrelated channel chatter")).ShouldBeTrue();
    }
}
