using Dotto.Application;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Dotto.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.Services;

public class SessionMessageStoreTests : TestDatabaseFixtureBase
{
    private SessionMessageStore CreateStore(ILogger<SessionMessageStore>? logger = null) =>
        new(DbContext, logger ?? new ListLogger<SessionMessageStore>());

    [Test]
    public async Task RecordAndLookupRoundTripAndAreRegisteredInDi()
    {
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddApplication()
            .AddDatabase(TestRun.GetConnectionString())
            .BuildServiceProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageStore>();

        await store.RecordAsync(9001, 41, "abc123");

        var mapping = await store.FindAsync(9001);
        mapping.ShouldNotBeNull();
        mapping!.TranscriptOwnerId.ShouldBe(41UL);
        mapping.TranscriptSessionId.ShouldBe("abc123");
        (await store.FindAsync(9002)).ShouldBeNull();
    }

    [Test]
    public async Task FullSizeDiscordSnowflakeMessageIdsRoundTripExactly()
    {
        var store = CreateStore();
        const ulong answerId = 1587204747256012910UL;
        const ulong ownerId = 276279540056195074UL;

        await store.RecordAsync(answerId, ownerId, "anfJTk");

        var mapping = await store.FindAsync(answerId);
        mapping.ShouldNotBeNull();
        mapping!.TranscriptOwnerId.ShouldBe(ownerId);
        mapping.TranscriptSessionId.ShouldBe("anfJTk");
        (await store.FindAsync(answerId + 1)).ShouldBeNull();
    }

    [Test]
    public async Task DuplicateMessageIdsAreIdempotentAndKeepTheFirstMapping()
    {
        var store = CreateStore();

        await store.RecordAsync(9001, 41, "abc123");
        await store.RecordAsync(9001, 42, "zzz999");

        var mapping = await store.FindAsync(9001);
        mapping!.TranscriptOwnerId.ShouldBe(41UL);
        mapping.TranscriptSessionId.ShouldBe("abc123");
        (await DbContext.AiSessionMessages.CountAsync()).ShouldBe(1);
    }

    [Test]
    public async Task RecordFailureIsLoggedAndDoesNotThrowIntoTheCaller()
    {
        var options = new DbContextOptionsBuilder<DottoDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=nope;Username=nope;Password=nope;Timeout=1")
            .Options;
        await using var brokenDb = new DottoDbContext(options);
        var logger = new ListLogger<SessionMessageStore>();
        var store = new SessionMessageStore(brokenDb, logger);

        await Should.NotThrowAsync(() => store.RecordAsync(9001, 41, "abc123"));

        logger.Entries.ShouldContain(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("9001"));
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
