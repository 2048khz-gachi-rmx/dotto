using Dotto.Application.Configuration;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.Services;

public class SessionHistoryStoreTests : TestDatabaseFixtureBase
{
    private SessionHistoryStore CreateStore() =>
        new(DbContext, NullLogger<SessionHistoryStore>.Instance);

    [Test]
    public async Task Save_StoresOneRowPerAuthorAndSession()
    {
        var store = CreateStore();
        var createdOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);

        (await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn)).ShouldBeTrue();

        (await store.ExistsAsync(41, "abc123")).ShouldBeTrue();
        First((await store.LoadAsync(41, "abc123"))?.Data, "first").ShouldBeTrue();

        // Another author's session with the same id is a different row.
        (await store.SaveAsync(42, "abc123", "{\"other\":true}", createdOn)).ShouldBeTrue();
        First((await store.LoadAsync(42, "abc123"))?.Data, "other").ShouldBeTrue();
    }

    [Test]
    public async Task Save_RefusesToOverwriteAnExistingSession()
    {
        var store = CreateStore();
        var createdOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);

        await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn);
        var overwritten = await store.SaveAsync(
            41, "abc123", "{\"second\":true}", createdOn.AddMinutes(1));

        overwritten.ShouldBeFalse();
        First((await store.LoadAsync(41, "abc123"))?.Data, "first").ShouldBeTrue();
        (await DbContext.SessionHistories.CountAsync()).ShouldBe(1);
    }

    [Test]
    public async Task Save_ReplacesTheRowOfTheSameRunAttempt()
    {
        var store = CreateStore();
        var createdOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);

        await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn);
        var replaced = await store.SaveAsync(41, "abc123", "{\"first\":false}", createdOn);

        replaced.ShouldBeTrue();
        First((await store.LoadAsync(41, "abc123"))?.Data, "first").ShouldBeFalse();
        (await DbContext.SessionHistories.CountAsync()).ShouldBe(1);
    }

    [Test]
    public async Task Load_ReturnsNullForAnUnknownSession()
    {
        var store = CreateStore();

        (await store.LoadAsync(41, "zzzzzz")).ShouldBeNull();
        (await store.ExistsAsync(41, "zzzzzz")).ShouldBeFalse();
    }


    [Test]
    public async Task LoadReturnsDataCreatedOnAndTranscriptKey()
    {
        var store = CreateStore();
        var createdOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);

        await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn);

        var loaded = await store.LoadAsync(41, "abc123");
        loaded.ShouldNotBeNull();
        loaded!.AuthorId.ShouldBe(41UL);
        loaded.SessionId.ShouldBe("abc123");
        loaded.CreatedOn.ShouldBe(createdOn);
        First(loaded.Data, "first").ShouldBeTrue();
    }

    [Test]
    public async Task ContinuationUpdateReplacesDataAndRepeatedContinuationsKeepTheRow()
    {
        var store = CreateStore();
        var originalCreatedOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);

        await store.SaveAsync(41, "abc123", "{\"first\":true}", originalCreatedOn);

        (await store.UpdateContinuationAsync(41, "abc123", "{\"second\":true}", originalCreatedOn))
            .ShouldBeTrue();
        var once = await store.LoadAsync(41, "abc123");
        once!.CreatedOn.ShouldBe(originalCreatedOn);
        First(once.Data, "second").ShouldBeTrue();

        (await store.UpdateContinuationAsync(41, "abc123", "{\"third\":true}", originalCreatedOn))
            .ShouldBeTrue();
        var twice = await store.LoadAsync(41, "abc123");
        twice!.CreatedOn.ShouldBe(originalCreatedOn);
        First(twice.Data, "third").ShouldBeTrue();
        (await DbContext.SessionHistories.CountAsync()).ShouldBe(1);
    }

    [Test]
    public async Task ContinuationUpdateRefusesUnrelatedOrRefreshedRows()
    {
        var store = CreateStore();
        var originalCreatedOn = new DateTime(2026, 11, 15, 3, 0, 0, DateTimeKind.Utc);

        await store.SaveAsync(41, "abc123", "{\"first\":true}", originalCreatedOn);
        await store.SaveAsync(42, "abc123", "{\"other\":true}", originalCreatedOn.AddMinutes(1));

        // Wrong original creation time (refreshed/stale continuation) is refused.
        (await store.UpdateContinuationAsync(
                41, "abc123", "{\"stale\":true}", originalCreatedOn.AddMinutes(5)))
            .ShouldBeFalse();
        First((await store.LoadAsync(41, "abc123"))!.Data, "first").ShouldBeTrue();

        // Unrelated author/id is refused.
        (await store.UpdateContinuationAsync(
                41, "zzz999", "{\"unrelated\":true}", originalCreatedOn))
            .ShouldBeFalse();

        // Deleted row whose id is later reused: stale original CreatedOn cannot overwrite it.
        DbContext.SessionHistories.Remove(
            await DbContext.SessionHistories.FindAsync(41UL, "abc123"));
        await DbContext.SaveChangesAsync();
        var newCreatedOn = originalCreatedOn.AddHours(1);
        await store.SaveAsync(41, "abc123", "{\"new\":true}", newCreatedOn);

        (await store.UpdateContinuationAsync(41, "abc123", "{\"stale\":true}", originalCreatedOn))
            .ShouldBeFalse();
        var reused = await store.LoadAsync(41, "abc123");
        reused!.CreatedOn.ShouldBe(newCreatedOn);
        First(reused.Data, "new").ShouldBeTrue();
    }

    // jsonb normalises whitespace, so compare the value rather than the text.
    private static bool First(string? data, string property) =>
        data is not null && JsonDocument.Parse(data).RootElement.GetProperty(property).GetBoolean();
}
