using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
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
using Dotto.Common.DateTimeProvider;
using Dotto.Discord.CommandHandlers.Ai;
using Dotto.Discord.Commands.Ai;
using Dotto.Infrastructure.Database;
using Dotto.Tests.Mocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetCord;
using NetCord.Gateway;
using NetCord.JsonModels;
using NetCord.Rest;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.Ai;

public class SessionContinuationIntegrationTests : TestDatabaseFixtureBase
{
    private const ulong ChannelId = 7;
    private const ulong GuildId = 9;
    private const ulong AliceId = 41;
    private const ulong BobId = 42;

    private static readonly GatewayClient Gateway =
        new(new BotToken("ODAzMzc3MjcwODc4MTA5NzI2.tHis.IS.not.A.ReAl.tOkeN"));

    private static readonly RestClient Rest =
        new(new BotToken("ODAzMzc3MjcwODc4MTA5NzI2.tHis.IS.not.A.ReAl.tOkeN"));

    private static readonly DateTime OriginalCreatedOn =
        new(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc);

    [Test]
    public async Task ReplyContinuationWorksAcrossUsersWithStorageHistoryMappingsAndOverviews()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotto-continuation-it-" + Guid.NewGuid().ToString("N"));
        try
        {
            var host = new Host(DbContext, root, sandboxEnabled: true);
            await host.HistoryStore.SaveAsync(
                AliceId, "abc123", HistoryData("old stored prompt", "alice question", "alice answer"),
                OriginalCreatedOn);
            await host.MessageStore.RecordAsync(500, AliceId, "abc123");

            var aliceWork = Path.Combine(host.Sandbox.WorkRoot, "41-abc123", "work");
            WriteFile(aliceWork, "edit.png", "alice file");
            WriteFile(aliceWork, Path.Combine("downloads", "video.mp4"), "alice video");
            var aliceOverviewDir = SessionOverviewDirectory.SessionsPath(host.Options.StorageBasePath, AliceId);
            Directory.CreateDirectory(aliceOverviewDir);
            var aliceOverviewFile = Path.Combine(aliceOverviewDir, "2026-11-14-22.30.56-abc123.md");
            await File.WriteAllTextAsync(aliceOverviewFile, "old overview");
            WriteFile(Path.Combine(host.Options.StorageBasePath, "41"), "alice-storage.txt", "alice storage");

            host.Client.Responses.Enqueue("alice continued answer");
            host.Client.Responses.Enqueue("bob continuation answer");
            host.Client.Responses.Enqueue("bob fresh answer");

            // Same-author continuation: reuses the key, row, work directory, and overview path.
            await host.Processor.HandleAsync(ReplyMessage(601, AliceId, "alice follow up", referenceId: 500));

            var aliceRow = await host.HistoryStore.LoadAsync(AliceId, "abc123");
            aliceRow.ShouldNotBeNull();
            aliceRow!.CreatedOn.ShouldBe(OriginalCreatedOn);
            aliceRow.Data.ShouldContain("alice question");
            aliceRow.Data.ShouldContain("alice answer");
            aliceRow.Data.ShouldContain("alice follow up");
            aliceRow.Data.ShouldContain("alice continued answer");
            (await DbContext.SessionHistories.CountAsync(h => h.AuthorId == AliceId)).ShouldBe(1);

            File.Exists(aliceOverviewFile).ShouldBeTrue();
            Directory.EnumerateFiles(aliceOverviewDir).Count().ShouldBe(1);
            var aliceOverview = await File.ReadAllTextAsync(aliceOverviewFile);
            aliceOverview.ShouldContain("alice continued answer");
            aliceOverview.ShouldNotContain("old overview");
            aliceOverview.ShouldNotContain("Source session:");

            File.Exists(Path.Combine(aliceWork, "edit.png")).ShouldBeTrue();
            var firstInit = host.Sandbox.Initializations.Last();
            firstInit.SessionId.ShouldBe("41-abc123");
            firstInit.CallerId.ShouldBe(AliceId);
            firstInit.ForkFromSessionId.ShouldBeNull();
            firstInit.StorageDir.ShouldBe(Path.Combine(host.Options.StorageBasePath, "41"));

            var aliceContinuationAnswerId = host.Processor.LastSentMessageId;
            var sameAuthorMapping = await host.MessageStore.FindAsync(aliceContinuationAnswerId);
            sameAuthorMapping.ShouldNotBeNull();
            sameAuthorMapping!.TranscriptOwnerId.ShouldBe(AliceId);
            sameAuthorMapping.TranscriptSessionId.ShouldBe("abc123");

            // The model saw current system prompt, restored stored conversation, then the new turn.
            var firstRequest = host.Client.Requests[0];
            firstRequest.Select(message => message.Role).ShouldBe(
                [ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User]);
            firstRequest[0].Text.ShouldBe("CURRENT SYSTEM PROMPT");
            firstRequest[1].Text.ShouldBe("alice question");
            firstRequest[2].Text.ShouldBe("alice answer");
            firstRequest[3].Text.ShouldContain("alice follow up");
            host.Client.ActiveKeysDuringCalls[0].ShouldContain(new SessionKey(AliceId, "abc123"));
            host.Active.ActiveKeys.ShouldBeEmpty();

            var aliceHistoryBeforeBob = aliceRow.Data;
            var aliceOverviewBeforeBob = aliceOverview;

            // Cross-user continuation: new transcript id owned by Bob, forked work, isolated overview.
            await host.Processor.HandleAsync(ReplyMessage(
                602, BobId, "bob follow up", referenceId: aliceContinuationAnswerId));

            var bobRow = await DbContext.SessionHistories.SingleOrDefaultAsync(h => h.AuthorId == BobId);
            bobRow.ShouldNotBeNull();
            bobRow!.SessionId.Length.ShouldBe(SessionIds.Length);
            bobRow.SessionId.ShouldNotBe("abc123");
            bobRow.Data.ShouldContain("alice question");
            bobRow.Data.ShouldContain("alice answer");
            bobRow.Data.ShouldContain("alice follow up");
            bobRow.Data.ShouldContain("alice continued answer");
            bobRow.Data.ShouldContain("bob follow up");
            bobRow.Data.ShouldContain("bob continuation answer");

            // Alice's row and overview stayed untouched.
            var aliceRowAfterBob = await host.HistoryStore.LoadAsync(AliceId, "abc123");
            aliceRowAfterBob!.Data.ShouldBe(aliceHistoryBeforeBob);
            aliceRowAfterBob.CreatedOn.ShouldBe(OriginalCreatedOn);
            (await File.ReadAllTextAsync(aliceOverviewFile)).ShouldBe(aliceOverviewBeforeBob);

            var bobOverviewDir = SessionOverviewDirectory.SessionsPath(host.Options.StorageBasePath, BobId);
            var bobOverviewFile = Directory.EnumerateFiles(bobOverviewDir).ShouldHaveSingleItem();
            Path.GetFileName(bobOverviewFile).ShouldEndWith($"-{bobRow.SessionId}.md");
            var bobOverview = await File.ReadAllTextAsync(bobOverviewFile);
            bobOverview.ShouldContain("bob continuation answer");
            bobOverview.ShouldContain("Source session: 41-abc123");

            var bobAnswerId = host.Processor.LastSentMessageId;
            var bobMapping = await host.MessageStore.FindAsync(bobAnswerId);
            bobMapping.ShouldNotBeNull();
            bobMapping!.TranscriptOwnerId.ShouldBe(BobId);
            bobMapping.TranscriptSessionId.ShouldBe(bobRow.SessionId);

            var bobInit = host.Sandbox.Initializations.Last();
            bobInit.SessionId.ShouldBe($"42-{bobRow.SessionId}");
            bobInit.CallerId.ShouldBe(BobId);
            bobInit.ForkFromSessionId.ShouldBe("41-abc123");
            bobInit.StorageDir.ShouldBe(Path.Combine(host.Options.StorageBasePath, "42"));
            bobInit.StorageDir.ShouldNotBe(firstInit.StorageDir);

            // Hardlink-forked /work: Bob sees Alice's file; Alice's in-place writes propagate;
            // Bob's local replacement leaves Alice's link and nested files intact.
            var bobWork = Path.Combine(host.Sandbox.WorkRoot, $"42-{bobRow.SessionId}", "work");
            var bobEdit = Path.Combine(bobWork, "edit.png");
            File.Exists(bobEdit).ShouldBeTrue();
            (await File.ReadAllTextAsync(bobEdit)).ShouldBe("alice file");
            File.Exists(Path.Combine(bobWork, "downloads", "video.mp4")).ShouldBeTrue();

            await File.WriteAllTextAsync(Path.Combine(aliceWork, "edit.png"), "alice shared update");
            (await File.ReadAllTextAsync(bobEdit)).ShouldBe("alice shared update");
            File.Delete(bobEdit);
            await File.WriteAllTextAsync(bobEdit, "bob local replacement");
            (await File.ReadAllTextAsync(Path.Combine(aliceWork, "edit.png"))).ShouldBe("alice shared update");
            File.Delete(Path.Combine(bobWork, "downloads", "video.mp4"));
            File.Exists(Path.Combine(aliceWork, "downloads", "video.mp4")).ShouldBeTrue();

            host.Client.ActiveKeysDuringCalls[1].ShouldContain(new SessionKey(AliceId, "abc123"));
            host.Client.ActiveKeysDuringCalls[1].ShouldContain(new SessionKey(BobId, bobRow.SessionId));
            host.Active.ActiveKeys.ShouldBeEmpty();

            // Fresh assistant entry (same path used by /ai, text, context menu): claims its own queued
            // key while in flight and records the delivered answer's mapping.
            var fresh = await host.Handler.Invoke(
                "fresh prompt", BobId, "bob", ChannelId, GuildId, 10 << 20, []);
            fresh.SessionId.ShouldNotBeNull();
            host.Client.ActiveKeysDuringCalls[2].ShouldContain(new SessionKey(BobId, fresh.SessionId!));
            host.Active.ActiveKeys.ShouldBeEmpty();
            await host.Handler.LogUploadedMedia(
                FakeMessage(7001, "bot answer"), fresh, BobId);
            var freshMapping = await host.MessageStore.FindAsync(7001);
            freshMapping.ShouldNotBeNull();
            freshMapping!.TranscriptOwnerId.ShouldBe(BobId);
            freshMapping.TranscriptSessionId.ShouldBe(fresh.SessionId);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task SandboxDisabledContinuationUpdatesHistoryAndMappingWithoutWorkOrOverview()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotto-continuation-off-" + Guid.NewGuid().ToString("N"));
        try
        {
            var host = new Host(DbcontextForThisTest(), root, sandboxEnabled: false);
            await host.HistoryStore.SaveAsync(
                AliceId, "abc123", HistoryData("old prompt", "alice question", "alice answer"),
                OriginalCreatedOn);
            await host.MessageStore.RecordAsync(500, AliceId, "abc123");
            host.Client.Responses.Enqueue("answer with sandbox disabled");

            await host.Processor.HandleAsync(ReplyMessage(601, AliceId, "follow up", referenceId: 500));

            var row = await host.HistoryStore.LoadAsync(AliceId, "abc123");
            row.ShouldNotBeNull();
            row!.Data.ShouldContain("follow up");
            row.Data.ShouldContain("answer with sandbox disabled");
            row.CreatedOn.ShouldBe(OriginalCreatedOn);
            host.Sandbox.Initializations.ShouldBeEmpty();
            var mapping = await host.MessageStore.FindAsync(host.Processor.LastSentMessageId);
            mapping.ShouldNotBeNull();
            mapping!.TranscriptSessionId.ShouldBe("abc123");
            Directory.Exists(host.Options.StorageBasePath).ShouldBeFalse();
            Directory.Exists(host.Sandbox.WorkRoot).ShouldBeFalse();
            host.Active.ActiveKeys.ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private DottoDbContext DbcontextForThisTest() => DbContext;

    private static string HistoryData(params string[] texts)
    {
        var messages = new List<ChatMessage>();
        foreach (var text in texts)
        {
            var role = text.StartsWith("old", StringComparison.Ordinal) ||
                       text.StartsWith("alice answer", StringComparison.Ordinal)
                ? text.StartsWith("old", StringComparison.Ordinal) ? ChatRole.System : ChatRole.Assistant
                : ChatRole.User;
            messages.Add(new ChatMessage(role, text));
        }
        return SessionHistorySerializer.Serialize(messages);
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static RestMessage FakeMessage(ulong id, string content)
    {
        var json = new JsonMessage
        {
            Id = id,
            ChannelId = ChannelId,
            GuildId = GuildId,
            Author = new JsonUser { Id = 999, Username = "dotto", IsBot = true },
            Content = content,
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

    private static Message ReplyMessage(
        ulong id, ulong authorId, string content, ulong referenceId)
    {
        var json = new JsonMessage
        {
            Id = id,
            ChannelId = ChannelId,
            GuildId = GuildId,
            Content = content,
            Type = MessageType.Reply,
            Author = new JsonUser
            {
                Id = authorId,
                Username = authorId == AliceId ? "alice" : "bob"
            },
            Attachments = [],
            Embeds = [],
            MentionedUsers = [],
            MentionedRoleIds = [],
            MentionedChannels = [],
            Reactions = [],
            Stickers = [],
            Components = [],
            MessageSnapshots = [],
            MessageReference = new JsonMessageReference
            {
                Type = MessageReferenceType.Reply,
                MessageId = referenceId
            }
        };
        return new Message(json, guild: null, channel: null, client: Rest);
    }

    private sealed class Host
    {
        public DottoDbContext DbContext { get; }
        public SessionHistoryStore HistoryStore { get; }
        public SessionMessageStore MessageStore { get; }
        public ActiveSessionRegistry Active { get; } = new();
        public SteeringRegistry Steering { get; } = new();
        public SandboxOptions Options { get; }
        public SimulatedSandbox Sandbox { get; }
        public ScriptedChatClient Client { get; } = new();
        public TestableHandler Handler { get; }
        public TestableProcessor Processor { get; }

        public Host(DottoDbContext dbContext, string root, bool sandboxEnabled)
        {
            DbContext = dbContext;
            HistoryStore = new SessionHistoryStore(dbContext, NullLogger<SessionHistoryStore>.Instance);
            MessageStore = new SessionMessageStore(dbContext, NullLogger<SessionMessageStore>.Instance);
            Options = new SandboxOptions
            {
                Enabled = sandboxEnabled,
                StorageBasePath = Path.Combine(root, "storage"),
                SessionStoreBytes = 1024 * 1024,
                SessionOverviewMaxBytes = 256 * 1024
            };
            Sandbox = new SimulatedSandbox(Options.StorageBasePath, Path.Combine(root, "sessions"));
            var settings = new AiSettings
            {
                BaseUrl = new Uri("http://localhost"),
                ApiKey = "test",
                AssistantModel = "test",
                ChatAssistant = new ChatAssistantSettings
                {
                    MaxTurns = 10,
                    MaxAttachments = 10,
                    Steering = new SteeringSettings { Enabled = true }
                }
            };
            var config = new LooseInteractionConfiguration(settings);
            var prompt = new FixedPromptProvider("CURRENT SYSTEM PROMPT");
            var factory = new FixedFactory(Client);
            var chat = new ChatAssistant(
                new ContextAccessor(),
                config,
                Microsoft.Extensions.Options.Options.Create(Options),
                NullLogger<ChatAssistant>.Instance,
                prompt,
                Sandbox,
                factory,
                HistoryStore,
                new EmptyMcpProvider(),
                Steering,
                new ImageInbox(),
                Active);
            var overviewWriter = new SessionOverviewWriter(
                Microsoft.Extensions.Options.Options.Create(Options),
                NullLogger<SessionOverviewWriter>.Instance);
            Handler = new TestableHandler(
                chat,
                Sandbox,
                config,
                dbContext,
                overviewWriter,
                MessageStore);
            Processor = new TestableProcessor(
                Steering, Active, MessageStore, HistoryStore, Handler, config);
            Client.OnCall = index => Client.ActiveKeysDuringCalls.Add([.. Active.ActiveKeys]);
        }
    }

    private sealed class TestableHandler(
        ChatAssistant chat,
        ISandbox sandbox,
        IInteractionConfiguration config,
        DottoDbContext db,
        ISessionOverviewWriter overviewWriter,
        ISessionMessageStore messageStore)
        : AiCommandHandler(
            chat,
            sandbox,
            Gateway,
            config,
            db,
            new FixedDateTimeProvider(),
            overviewWriter,
            NullLogger<AiCommandHandler>.Instance,
            new NullTriggeringImageLoader(),
            messageStore: messageStore)
    {
        internal override ulong? SelfUserId => 999;
    }

    private sealed class TestableProcessor(
        SteeringRegistry steering,
        ActiveSessionRegistry active,
        ISessionMessageStore messages,
        ISessionHistoryStore history,
        AiCommandHandler handler,
        IInteractionConfiguration config)
        : AiMessageProcessor(
            steering, active, messages, history, handler, config, Rest, NullLogger<AiMessageProcessor>.Instance)
    {
        private ulong _nextId = 1000;

        public List<(ulong Id, MessageProperties Properties)> Posts { get; } = [];
        public List<(ulong Id, MessageOptions Options)> Edits { get; } = [];
        public List<ulong> Deleted { get; } = [];
        public ulong LastSentMessageId => Edits.Count > 0 ? Edits[^1].Id : Posts.Count > 0 ? Posts[^1].Id : 0;

        internal override Task<RestMessage> PostMessageAsync(ulong channelId, MessageProperties properties)
        {
            var id = _nextId++;
            Posts.Add((id, properties));
            return Task.FromResult(FakeMessage(id, properties.Content ?? ""));
        }

        internal override Task<RestMessage> EditMessageAsync(RestMessage message, Action<MessageOptions> options)
        {
            var opts = (MessageOptions)Activator.CreateInstance(typeof(MessageOptions), nonPublic: true)!;
            options(opts);
            Edits.Add((message.Id, opts));
            return Task.FromResult(FakeMessage(message.Id, opts.Content ?? ""));
        }

        internal override Task DeleteMessageAsync(RestMessage message)
        {
            Deleted.Add(message.Id);
            return Task.CompletedTask;
        }
    }


    private sealed class ScriptedChatClient : IChatClient
    {
        public Queue<string> Responses { get; } = new();
        public List<List<ChatMessage>> Requests { get; } = [];
        public List<IReadOnlyCollection<SessionKey>> ActiveKeysDuringCalls { get; } = [];
        public Action<int>? OnCall { get; set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Capture(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Next())));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var text = Capture(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        private string Capture(IEnumerable<ChatMessage> messages)
        {
            var index = Requests.Count;
            Requests.Add(messages.Select(m => new ChatMessage(m.Role, m.Text)).ToList());
            OnCall?.Invoke(index);
            return Responses.Count > 0 ? Responses.Dequeue() : "fallback answer";
        }

        private string Next() => Capture([]);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FixedFactory(ScriptedChatClient client) : IAiAgentFactory
    {
        public IChatClient CreateChatClient(AiSettings settings) => client;
        public IReadOnlyList<AgentTool> BuildTools(AgentRun run, ulong authorId) => [];
    }

    private sealed class FixedPromptProvider(string prompt) : IPromptProvider
    {
        public Task<string?> RenderAsync(
            string key, object context, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(prompt);
    }

    private sealed class EmptyMcpProvider : IMcpToolProvider
    {
        public Task<McpToolLease> ResolveAsync(
            AiSettings settings, ulong userId, CancellationToken cancellationToken) =>
            Task.FromResult(McpToolLease.Empty);
    }

    private sealed class FixedDateTimeProvider : IDateTimeProvider
    {
        public DateTime UtcNow => DateTime.UtcNow;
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

    private sealed class SimulatedSandbox : ISandbox
    {
        public string StorageRoot { get; }
        public string WorkRoot { get; }
        public List<InitRecord> Initializations { get; } = [];
        public SandboxMetadata Metadata { get; private set; } = null!;
        public ISandboxContainer? Container => null;

        public SimulatedSandbox(string storageRoot, string workRoot)
        {
            StorageRoot = storageRoot;
            WorkRoot = workRoot;
        }

        public Task<SandboxMetadata> InitializeAsync(
            string sessionId, ulong callerId, CancellationToken ct, string? forkFromSessionId = null)
        {
            var storageDir = Path.Combine(StorageRoot, callerId.ToString());
            Directory.CreateDirectory(storageDir);
            var workDir = Path.Combine(WorkRoot, sessionId, "work");
            Directory.CreateDirectory(workDir);
            if (forkFromSessionId is not null)
            {
                var source = Path.Combine(WorkRoot, forkFromSessionId, "work");
                if (Directory.Exists(source))
                    ForkDirectory(source, workDir);
            }
            Initializations.Add(new InitRecord(sessionId, callerId, forkFromSessionId, storageDir, workDir));
            Metadata = new SandboxMetadata(sessionId, callerId, storageDir, forkFromSessionId);
            return Task.FromResult(Metadata);
        }

        public Task<ISandboxContainer> EnsureStartedAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static void ForkDirectory(string source, string target)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(source))
            {
                var name = Path.GetFileName(entry);
                var dest = Path.Combine(target, name);
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(dest);
                    ForkDirectory(entry, dest);
                }
                else
                {
                    if (File.Exists(dest))
                        File.Delete(dest);
                    if (Link(entry, dest) != 0)
                        File.Copy(entry, dest);
                }
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int link(string oldpath, string newpath);

        private static int Link(string oldpath, string newpath) => link(oldpath, newpath);
    }

    private sealed record InitRecord(
        string SessionId,
        ulong CallerId,
        string? ForkFromSessionId,
        string StorageDir,
        string WorkDir);
}
