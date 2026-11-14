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
        var createdOn = TestDateTimeProvider.UtcNow;

        (await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn)).ShouldBeTrue();

        (await store.ExistsAsync(41, "abc123")).ShouldBeTrue();
        First(await store.LoadAsync(41, "abc123"), "first").ShouldBeTrue();

        // Another author's session with the same id is a different row.
        (await store.SaveAsync(42, "abc123", "{\"other\":true}", createdOn)).ShouldBeTrue();
        First(await store.LoadAsync(42, "abc123"), "other").ShouldBeTrue();
    }

    [Test]
    public async Task Save_RefusesToOverwriteAnExistingSession()
    {
        var store = CreateStore();
        var createdOn = TestDateTimeProvider.UtcNow;

        await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn);
        var overwritten = await store.SaveAsync(
            41, "abc123", "{\"second\":true}", createdOn.AddMinutes(1));

        overwritten.ShouldBeFalse();
        First(await store.LoadAsync(41, "abc123"), "first").ShouldBeTrue();
        (await DbContext.SessionHistories.CountAsync()).ShouldBe(1);
    }

    [Test]
    public async Task Save_ReplacesTheRowOfTheSameRunAttempt()
    {
        var store = CreateStore();
        var createdOn = TestDateTimeProvider.UtcNow;

        await store.SaveAsync(41, "abc123", "{\"first\":true}", createdOn);
        var replaced = await store.SaveAsync(41, "abc123", "{\"first\":false}", createdOn);

        replaced.ShouldBeTrue();
        First(await store.LoadAsync(41, "abc123"), "first").ShouldBeFalse();
        (await DbContext.SessionHistories.CountAsync()).ShouldBe(1);
    }

    [Test]
    public async Task Load_ReturnsNullForAnUnknownSession()
    {
        var store = CreateStore();

        (await store.LoadAsync(41, "zzzzzz")).ShouldBeNull();
        (await store.ExistsAsync(41, "zzzzzz")).ShouldBeFalse();
    }

    // jsonb normalises whitespace, so compare the value rather than the text.
    private static bool First(string? data, string property) =>
        data is not null && JsonDocument.Parse(data).RootElement.GetProperty(property).GetBoolean();
}
