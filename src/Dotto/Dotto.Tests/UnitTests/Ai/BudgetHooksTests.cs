using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Drives <see cref="BudgetHooks"/> the way the loop does — request, calls, turn end — to pin turn
/// counting, warning thresholds, refusal past the limit and argument previews.
/// </summary>
public class BudgetHooksTests
{
    [Test]
    public async Task WarnsBeforeAndOnTheLastTurn_AndRefusesPastTheLimit()
    {
        var driver = new Driver(maxTurns: 20);
        var results = new List<string>();

        for (var turn = 1; turn <= 20; turn++)
            results.Add(await driver.TurnAsync(("ExecuteCommand", $"whois {turn}")));

        // A warning is read by the next request, so it belongs to the turn before the last one.
        results[13].ShouldNotContain(AgentProgress.ApproachingLimitWarning);
        results[14].ShouldContain(AgentProgress.ApproachingLimitWarning);
        results[18].ShouldContain(AgentProgress.LastTurnWarning);
        results.ShouldAllBe(result => result.Contains("Exit code: 0"));

        var refused = await driver.TurnAsync(("ExecuteCommand", "whois 21"));

        refused.ShouldBe(AgentProgress.TurnLimitNotice);
        driver.Progress.CallCount.ShouldBe(20);
        driver.Progress.RefusedCalls.ShouldBe(1);
        driver.Progress.Warnings.Count.ShouldBe(2);
        driver.Run.StopRequested.ShouldBeFalse();
    }

    [Test]
    public async Task AllowsEveryCallTheModelAsksForInOneTurn()
    {
        var driver = new Driver(maxTurns: 2);

        var result = await driver.TurnAsync(
            ("ExecuteCommand", "cmd 0"),
            ("ExecuteCommand", "cmd 1"),
            ("ExecuteCommand", "cmd 2"),
            ("ExecuteCommand", "cmd 3"),
            ("ExecuteCommand", "cmd 4"));

        result.ShouldNotContain(AgentProgress.TurnLimitNotice);
        driver.Progress.CallCount.ShouldBe(5);
        driver.Progress.RefusedCalls.ShouldBe(0);
        driver.Progress.Turns.ShouldBe(1);
    }

    [Test]
    public async Task ExemptToolStillRunsPastTheLimit()
    {
        var driver = new Driver(maxTurns: 1, exemptFromTurnLimit: true);

        await driver.TurnAsync(("UploadFile", "/storage/tmp/wacky3.mp4"));
        var late = await driver.TurnAsync(("UploadFile", "/storage/tmp/wacky3.mp4"));

        late.ShouldBe("Exit code: 0");
        driver.Progress.CallCount.ShouldBe(2);
        driver.Progress.RefusedCalls.ShouldBe(0);
    }

    [Test]
    public async Task TwoTurnsOfOnlyRefusalsEndTheRun()
    {
        var driver = new Driver(maxTurns: 1);

        await driver.TurnAsync(("ExecuteCommand", "first"));
        await driver.TurnAsync(("ExecuteCommand", "second"));
        driver.Run.StopRequested.ShouldBeFalse();

        await driver.TurnAsync(("ExecuteCommand", "third"));

        driver.Run.StopReason.ShouldBe(AgentStopReason.TurnLimit);
        driver.Progress.RefusedCalls.ShouldBe(2);
    }

    [Test]
    public async Task RecordsTheFirstNonEmptyArgumentAsThePreview()
    {
        var driver = new Driver(maxTurns: 20);

        await driver.TurnAsync(("ExecuteCommand", "whois 15"));

        var call = driver.Progress.Calls[0];
        call.ArgumentPreview.ShouldBe("whois 15");
        call.Result.ShouldBeOfType<TextToolResult>().Text.ShouldBe("Exit code: 0");
        call.Completed.ShouldBeTrue();
    }

    [Test]
    public void ArgumentPreview_UsesTheFirstNonEmptyArgumentAndTruncates()
    {
        BudgetHooks.DescribeArguments(new Dictionary<string, object?>
        {
            ["cwd"] = "",
            ["command"] = "ffmpeg -i in.mp4 out.mp4",
            ["timeout"] = "long"
        }).ShouldBe("ffmpeg -i in.mp4 out.mp4");

        var preview = BudgetHooks.DescribeArguments(
            new Dictionary<string, object?> { ["command"] = new string('x', 400) });

        preview.Length.ShouldBe(AgentProgress.ArgumentPreviewLength + 1);
        preview.ShouldEndWith(AgentProgress.TruncationMarker.ToString());
    }

    /// <summary>Mimics the loop's point order for a single turn.</summary>
    private sealed class Driver
    {
        private readonly BudgetHooks _hooks;

        public Driver(int maxTurns, bool exemptFromTurnLimit = false)
        {
            Progress = new AgentProgress(maxTurns);
            _hooks = new BudgetHooks(() => Progress);
            Exempt = exemptFromTurnLimit;
        }

        public AgentProgress Progress { get; }

        public AgentRun Run { get; } = new();

        private bool Exempt { get; }

        public async Task<string> TurnAsync(params (string Name, string Command)[] calls)
        {
            Run.Turn++;
            await Step(_hooks.OnRequest(Run, new AgentRequest([], new ChatOptions()), default));

            var results = new List<string>();
            foreach (var (name, command) in calls)
            {
                var tool = new AgentTool(
                    AIFunctionFactory.Create((string command) => command, name),
                    Exempt);
                var call = new AgentToolCall(
                    new FunctionCallContent($"call_{Run.Turn}_{results.Count}", name,
                        new Dictionary<string, object?> { ["command"] = command }),
                    tool);

                await Step(_hooks.OnToolCallStarting(Run, call, default));
                call.Result = call.Refusal ?? "Exit code: 0";
                await Step(_hooks.OnToolCallCompleted(Run, call, default));

                results.Add(call.Result ?? string.Empty);
            }

            await Step(_hooks.OnTurnCompleted(Run, default));
            return string.Join('\n', results);
        }

        private Task Step(HookStep? step) =>
            step is null ? Task.CompletedTask : step(Run, CancellationToken.None).AsTask();
    }
}
