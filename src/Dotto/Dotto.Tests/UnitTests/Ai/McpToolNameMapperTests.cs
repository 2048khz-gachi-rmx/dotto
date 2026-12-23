using Dotto.Ai.Mcp;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpToolNameMapperTests
{
    private readonly McpToolNameMapper _mapper = new();

    [Test]
    public void Names_AreLowercasePrefixedAndSanitized()
    {
        var mapped = _mapper.Map([
            McpTestTools.Connection("GitHub", true,
                McpTestTools.Tool("List Issues!"),
                McpTestTools.Tool("do:thing"))
        ]);

        mapped.Select(tool => tool.Name).ShouldBe([
            "mcp__github__list_issues",
            "mcp__github__do_thing"
        ]);
    }

    [Test]
    public void DisplayName_ReadsAsAServerAndTool()
    {
        McpToolNameMapper.DisplayName("mcp__github__list_issues")
            .ShouldBe("MCP: github.list_issues");
        McpToolNameMapper.DisplayName("mcp__notes__do_thing")
            .ShouldBe("MCP: notes.do_thing");
    }

    [Test]
    public void DisplayName_LeavesBuiltInToolNamesAlone()
    {
        McpToolNameMapper.DisplayName("DownloadMedia").ShouldBe("DownloadMedia");
        McpToolNameMapper.DisplayName("ForkSession").ShouldBe("ForkSession");
    }

    [Test]
    public void Names_AreIndependentOfConnectionAndToolOrder()
    {
        var first = _mapper.Map([
            McpTestTools.Connection("a", true, McpTestTools.Tool("x"), McpTestTools.Tool("y")),
            McpTestTools.Connection("b", false, McpTestTools.Tool("z"))
        ]);

        var second = _mapper.Map([
            McpTestTools.Connection("b", false, McpTestTools.Tool("z")),
            McpTestTools.Connection("a", true, McpTestTools.Tool("y"), McpTestTools.Tool("x"))
        ]);

        first.Select(tool => tool.Name).ShouldBe(second.Select(tool => tool.Name));
    }

    [Test]
    public void Collisions_GetAStableSuffix()
    {
        var mapped = _mapper.Map([
            McpTestTools.Connection("s", true,
                McpTestTools.Tool("a b"),
                McpTestTools.Tool("a.b"))
        ]);

        mapped.Count.ShouldBe(2);
        mapped.Select(tool => tool.Name).Distinct().Count().ShouldBe(2);
        mapped.Count(tool => tool.Name == "mcp__s__a_b").ShouldBe(1);
        mapped.Count(tool => tool.Name.StartsWith("mcp__s__a_b_")).ShouldBe(1);
    }

    [Test]
    public void LongNames_AreCappedAt64AndKeepThePrefix()
    {
        var mapped = _mapper.Map([
            McpTestTools.Connection("server", true, McpTestTools.Tool(new string('x', 200)))
        ]);

        var name = mapped.ShouldHaveSingleItem().Name;
        name.Length.ShouldBe(64);
        name.ShouldStartWith("mcp__server__");
    }

    [Test]
    public void LongNames_ThatCollideStillGetAStableSuffix()
    {
        var prefix = new string('x', 200);

        var mapped = _mapper.Map([
            McpTestTools.Connection("server", true,
                McpTestTools.Tool(prefix + "a"),
                McpTestTools.Tool(prefix + "b"))
        ]);

        mapped.Count.ShouldBe(2);
        mapped.Select(tool => tool.Name).Distinct().Count().ShouldBe(2);
        mapped.ShouldAllBe(tool => tool.Name.Length == 64);
        mapped.ShouldAllBe(tool => tool.Name.StartsWith("mcp__server__"));
    }
}
