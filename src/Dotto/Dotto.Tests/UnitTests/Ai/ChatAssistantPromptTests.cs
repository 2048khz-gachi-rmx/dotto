using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Prompts;
using Dotto.Ai.Settings;
using Dotto.Application.Configuration;
using Dotto.Tests.Mocks;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins how injected context notes surface in the system prompt.
/// </summary>
public class ChatAssistantPromptTests
{
    private const string NotesHeader = "Additional context for this interaction:";

    private static ChatAssistantContext CreateContext(params ContextNote[] notes) =>
        CreateContext(100L << 20, notes);

    private static ChatAssistantContext CreateContext(long deliveryLimitBytes, params ContextNote[] notes) => new()
    {
        CallerId = 1,
        CallerName = "caller",
        ChannelId = 2,
        GuildId = 0,
        Notes = [.. notes],
        DeliveryLimitBytes = deliveryLimitBytes
    };

    private static async Task<string> RenderAsync(ChatAssistantContext context, bool sandboxEnabled = false)
    {
        var settings = new AiSettings
        {
            BaseUrl = new Uri("http://localhost"),
            ApiKey = "test",
            AssistantModel = "test",
            Prompts =
            {
                ["ChatAssistant"] = new PromptSource { Type = PromptType.Resource, Path = "ChatAssistant.liquid" }
            },
        };

        var configuration = new StubInteractionConfiguration().With(settings);
        configuration.SetScope(new InteractionScope(null, 2, 1));

        var provider = new PromptProvider(configuration, new PromptTemplateCache());
        var renderContext = ChatAssistant.BuildTemplateContext(context, sandboxEnabled);

        var prompt = await provider.RenderAsync("ChatAssistant", renderContext);
        prompt.ShouldNotBeNull();
        return prompt;
    }

    [Test]
    public async Task Render_WithNote_RendersTitleAndBody()
    {
        var prompt = await RenderAsync(CreateContext(
            new ContextNote("Message history", "Direct messages have no history.")));

        prompt.ShouldContain(NotesHeader);
        prompt.ShouldContain("- Message history: Direct messages have no history.");
    }

    [Test]
    public async Task Render_WithoutNotes_OmitsTheSection()
    {
        var prompt = await RenderAsync(CreateContext());

        prompt.ShouldNotContain(NotesHeader);
    }

    [Test]
    public async Task Render_WithMcpTools_DescribesNamingAndUntrustedOutput()
    {
        var context = CreateContext();
        context.McpToolsEnabled = true;
        context.McpServerCount = 2;

        var prompt = await RenderAsync(context);

        prompt.ShouldContain("mcp__<server>__<tool>");
        prompt.ShouldContain("untrusted data");
        prompt.ShouldContain("2 MCP server(s)");
    }

    [Test]
    public async Task Render_WithoutMcpTools_OmitsTheParagraph()
    {
        var prompt = await RenderAsync(CreateContext());

        prompt.ShouldNotContain("mcp__<server>__<tool>");
    }

    [Test]
    public async Task Render_WithToolsEnabled_DisclosesTheTurnBudget()
    {
        var prompt = await RenderAsync(CreateContext(), sandboxEnabled: true);

        prompt.ShouldContain("limited number of turns");
        prompt.ShouldContain("several tools in the same turn");
        prompt.ShouldContain("approaching the limit");
        prompt.ShouldContain("last turn");
    }

    [Test]
    public async Task Render_WithToolsEnabled_DescribesTheOverviewStore()
    {
        var prompt = await RenderAsync(CreateContext(), sandboxEnabled: true);

        prompt.ShouldContain("/storage/.dotto/sessions/");
        prompt.ShouldContain("yyyy-mm-dd-hh.mm.ss-xxxxxx.md");
        prompt.ShouldContain("pruned");
    }

    [Test]
    public async Task Render_WithToolsEnabled_StatesWhatDeliveryAcceptsAndThatCodecsPlay()
    {
        var prompt = await RenderAsync(CreateContext(100L << 20), sandboxEnabled: true);

        prompt.ShouldContain("up to 100 MB");
        prompt.ShouldContain("re-hosted");
        prompt.ShouldContain("H.264, HEVC, VP9 and AV1");
        prompt.ShouldContain("Do not re-encode");
        prompt.ShouldContain("must end in");
    }

    [Test]
    public async Task Render_WithoutADeliveryLimit_OmitsTheSizeAdvice()
    {
        var prompt = await RenderAsync(CreateContext(0), sandboxEnabled: true);

        prompt.ShouldNotContain("Do not re-encode");
    }

    [Test]
    public async Task Render_WithoutTools_OmitsTheOverviewStore()
    {
        var prompt = await RenderAsync(CreateContext());

        prompt.ShouldNotContain(".dotto/sessions");
    }

    [Test]
    public async Task Render_DocumentsTheImageTools()
    {
        var prompt = await RenderAsync(CreateContext(), sandboxEnabled: true);

        prompt.ShouldContain("ReadImageFromUrl");
        prompt.ShouldContain("ReadImageFromSandbox");
        prompt.ShouldContain("next");
        prompt.ShouldContain("animated");
        prompt.ShouldContain("first frame");
    }

    [Test]
    public async Task Render_WithoutTheSandbox_KeepsTheUrlReaderOnly()
    {
        var prompt = await RenderAsync(CreateContext());

        prompt.ShouldContain("ReadImageFromUrl");
        prompt.ShouldNotContain("ReadImageFromSandbox");
        prompt.ShouldNotContain("DownloadMedia");
    }
}
