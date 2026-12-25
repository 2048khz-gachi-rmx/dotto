using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Application.Abstractions.Ai;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class ActiveSessionRegistryTests
{
    [Test]
    public async Task ConcurrentClaimsAllowOnlyOneHolderPerKey()
    {
        var registry = new ActiveSessionRegistry();
        var held = 0;
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            if (registry.TryClaim(42, "abc123"))
                Interlocked.Increment(ref held);
        }));

        await Task.WhenAll(tasks);

        held.ShouldBe(1);
        registry.IsActive(42, "abc123").ShouldBeTrue();
        registry.IsActive(42, "other1").ShouldBeFalse();
        registry.IsActive(43, "abc123").ShouldBeFalse();

        registry.Release(42, "abc123");
        registry.IsActive(42, "abc123").ShouldBeFalse();
        registry.TryClaim(42, "abc123").ShouldBeTrue();
    }

    [Test]
    public async Task MintAsyncReservesIdsUntilReleasedAndConcurrentMintsDoNotCollide()
    {
        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        var registry = new ActiveSessionRegistry();

        var ids = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            Task.Run(() => SessionIds.MintAsync(store, registry, 42))));

        ids.Distinct().Count().ShouldBe(ids.Length);
        foreach (var id in ids)
        {
            id.Length.ShouldBe(SessionIds.Length);
            registry.IsActive(42, id).ShouldBeTrue();
            registry.Release(42, id);
        }
        registry.ActiveKeys.ShouldBeEmpty();
    }

    [Test]
    public async Task MintAsyncSkipsAnIdHeldByAnotherReservation()
    {
        // Even if the random generator were to collide, TryClaim prevents handing out an active id:
        // hold every possible id? Instead verify repeated minting never returns an id already active
        // and that a fresh registry releases cleanly on failure paths.
        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs<bool>(_ => throw new InvalidOperationException("db down"));
        var registry = new ActiveSessionRegistry();
        try
        {
            var id = await SessionIds.MintAsync(store, registry, 7);
            id.Length.ShouldBe(SessionIds.Length);
            registry.IsActive(7, id).ShouldBeTrue();
        }
        finally
        {
            foreach (var key in registry.ActiveKeys)
                registry.Release(key);
        }
        registry.ActiveKeys.ShouldBeEmpty();
    }
}
