using Dotto.Ai.Mcp;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpPromptBudgetTests
{
    [Test]
    public void ToolChars_CountsNameDescriptionAndRawSchema()
    {
        var tool = McpTestTools.Tool("tool", "desc", """{"type":"object","properties":{"a":{"type":"string"}}}""");
        var named = new McpNamedTool("server", true, tool, "mcp__server__tool");

        McpPromptBudget.ToolChars(named).ShouldBe(
            "mcp__server__tool".Length + "desc".Length + tool.JsonSchema.GetRawText().Length);
    }

    [Test]
    public void HandlesNullDescription()
    {
        var named = new McpNamedTool(
            "server", true, McpTestTools.Tool("tool"), "mcp__server__tool");

        McpPromptBudget.ToolChars(named).ShouldBe(
            "mcp__server__tool".Length + named.Tool.JsonSchema.GetRawText().Length);
    }

    [Test]
    public void EnsureFits_ThrowsWithPerServerBreakdown()
    {
        var tools = new[]
        {
            new McpNamedTool("a", true, McpTestTools.Tool("one", new string('x', 100)), "mcp__a__one"),
            new McpNamedTool("b", false, McpTestTools.Tool("two", new string('x', 100)), "mcp__b__two")
        };

        var exception = Should.Throw<McpPromptBudgetExceededException>(
            () => McpPromptBudget.EnsureFits(tools, maxChars: 50));

        exception.MaxChars.ShouldBe(50);
        exception.ServerChars.Keys.ShouldBe(["a", "b"]);
        exception.Breakdown.ShouldContain("- a:");
        exception.Breakdown.ShouldContain("- b:");
        exception.PublicMessage.ShouldNotContain("mcp__a__one");
    }

    [Test]
    public void EnsureFits_AcceptsAFittingSet()
    {
        var tools = new[]
        {
            new McpNamedTool("a", true, McpTestTools.Tool("one"), "mcp__a__one")
        };

        Should.NotThrow(() => McpPromptBudget.EnsureFits(tools, maxChars: 10_000));
    }
}
