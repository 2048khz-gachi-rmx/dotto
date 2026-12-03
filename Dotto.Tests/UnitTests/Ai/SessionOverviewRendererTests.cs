using Dotto.Ai.Agents.Sessions;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>Pins what a session overview says, and what it deliberately omits.</summary>
public class SessionOverviewRendererTests
{
    private static SessionOverview CreateOverview(
        string answer = "The answer.",
        ulong guildId = 9,
        Action<SessionOverview>? configure = null)
    {
        var overview = new SessionOverview
        {
            SessionId = "ahs72k",
            CallerId = 42,
            CallerName = "tester",
            ChannelId = 7,
            GuildId = guildId,
            StartedUtc = new DateTime(2026, 11, 14, 22, 30, 56, DateTimeKind.Utc),
            Duration = TimeSpan.FromSeconds(12.6),
            Turns = 3,
            Prompt = "do the thing",
            Answer = answer
        };

        configure?.Invoke(overview);
        return overview;
    }

    [Test]
    public void Render_HeaderNamesTheRun()
    {
        var rendered = SessionOverviewRenderer.Render(CreateOverview());

        rendered.ShouldContain("# Session ahs72k");
        rendered.ShouldContain("tester (42)");
        rendered.ShouldContain("Channel: 7");
        rendered.ShouldContain("Guild: 9");
        rendered.ShouldContain("Started: 2026-11-14 22:30:56 UTC");
        rendered.ShouldContain("Duration: 12.6s");
        rendered.ShouldContain("Turns: 3");
        rendered.ShouldContain("Outcome: ok");
    }

    [Test]
    public void Render_DirectMessage_HasNoGuildId()
    {
        var rendered = SessionOverviewRenderer.Render(CreateOverview(guildId: 0));

        rendered.ShouldContain("Guild: direct message");
    }

    [Test]
    public void Render_ContainsTheWholeAnswerNotAnExcerpt()
    {
        var answer = new string('x', 5000);

        var rendered = SessionOverviewRenderer.Render(CreateOverview(answer));

        rendered.ShouldContain(answer);
    }

    [Test]
    public void Render_ClipsArgumentsAndOutputWithAMarker()
    {
        var overview = CreateOverview(configure: o => o.Calls =
        [
            new SessionOverviewCall(
                "ExecuteCommand",
                new string('a', SessionOverviewRenderer.ArgumentsClip + 100),
                new string('b', SessionOverviewRenderer.OutputClip + 100),
                1,
                false,
                true)
        ]);

        var rendered = SessionOverviewRenderer.Render(overview);

        rendered.ShouldContain(new string('a', SessionOverviewRenderer.ArgumentsClip));
        rendered.ShouldNotContain(new string('a', SessionOverviewRenderer.ArgumentsClip + 1));
        rendered.ShouldContain(new string('b', SessionOverviewRenderer.OutputClip));
        rendered.ShouldContain("[truncated]");
    }

    [Test]
    public void Render_KeepsContentThatLooksLikeAFence()
    {
        var overview = CreateOverview(configure: o => o.Calls =
        [
            new SessionOverviewCall("ExecuteCommand", "cat x", "before\n```\nafter", 1, false, true)
        ]);

        var rendered = SessionOverviewRenderer.Render(overview);

        // A longer fence than the content contains, so the block cannot close early.
        rendered.ShouldContain("````text\nbefore\n```\nafter\n````");
    }

    [Test]
    public void Render_ListsWarningsTheSourceSessionAndTheOutcome()
    {
        var overview = CreateOverview(configure: o =>
        {
            o.Outcome = SessionOverviewOutcome.TurnLimit;
            o.SourceSessionId = "ab12cd";
            o.Warnings = ["Turn limit warning: wrap up."];
            o.Error = "InvalidOperationException: boom";
        });

        var rendered = SessionOverviewRenderer.Render(overview);

        rendered.ShouldContain("Outcome: turn limit exhausted");
        rendered.ShouldContain("Source session: ab12cd");
        rendered.ShouldContain("Turn limit warning: wrap up.");
        rendered.ShouldContain("Error: InvalidOperationException: boom");
    }

    [Test]
    public void Render_SaysTheFullHistoryIsElsewhere()
    {
        var rendered = SessionOverviewRenderer.Render(CreateOverview());

        rendered.ShouldContain("This is an abbreviated overview; the session's full conversation is not stored in this file");
        // Before the body: a per-file cap truncates the tail, and the caveat must survive it.
        rendered.IndexOf("not stored in this file", StringComparison.Ordinal)
            .ShouldBeLessThan(rendered.IndexOf("## Answer", StringComparison.Ordinal));
    }

    [Test]
    public void Render_MarksRefusedAndFailedCalls()
    {
        var overview = CreateOverview(configure: o => o.Calls =
        [
            new SessionOverviewCall("ExecuteCommand", "", "refused", 3, false, false),
            new SessionOverviewCall("DownloadMedia", "", "boom", 1, true, true)
        ]);

        var rendered = SessionOverviewRenderer.Render(overview);

        rendered.ShouldContain("### 1. ExecuteCommand (turn 3) — refused: turn limit");
        rendered.ShouldContain("### 2. DownloadMedia (turn 1) — failed");
    }
}
