using System.Text.Json;
using Dotto.Ai.Mcp;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpResultShaperTests
{
    [Test]
    public void JoinsTextBlocks()
    {
        var result = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "one" },
                new TextContentBlock { Text = "two" }
            ]
        };

        McpResultShaper.Shape(result, 1_000).ShouldBe("one\ntwo");
    }

    [Test]
    public void ReplacesNonTextBlocksWithPlaceholders()
    {
        var result = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "before" },
                ImageContentBlock.FromBytes(new byte[] { 1, 2, 3 }, "image/png"),
                new ResourceLinkBlock { Uri = "https://example.com/file", Name = "file" }
            ]
        };

        var text = McpResultShaper.Shape(result, 1_000);

        text.ShouldContain("before");
        text.ShouldContain("[image omitted: image/png, 3 bytes]");
        text.ShouldContain("[resource omitted: https://example.com/file]");
    }

    [Test]
    public void TruncatesAtTheCapWithAMarker()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = new string('x', 100) }]
        };

        var text = McpResultShaper.Shape(result, 20);

        text.ShouldBe(new string('x', 20) + "\n...[truncated]");
    }

    [Test]
    public void EmptyResult_IsEmptyText()
    {
        McpResultShaper.Shape(new CallToolResult { Content = [] }, 100).ShouldBeEmpty();
    }

    [Test]
    public void StructuredContentIsRelayedWhenThereAreNoContentBlocks()
    {
        var result = new CallToolResult
        {
            Content = [],
            StructuredContent = JsonDocument.Parse("""{"answer":42}""").RootElement
        };

        McpResultShaper.Shape(result, 1_000).ShouldBe("""{"answer":42}""");
    }

    [Test]
    public void StructuredContentIsNotDuplicatedWhenTextBlocksArePresent()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = """{"answer":42}""" }],
            StructuredContent = JsonDocument.Parse("""{"answer":42}""").RootElement
        };

        McpResultShaper.Shape(result, 1_000).ShouldBe("""{"answer":42}""");
    }
}
