using System.Text;
using ModelContextProtocol.Protocol;

namespace Dotto.Ai.Mcp;

/// <summary>
/// Turns an MCP result into the text the model reads. Text blocks are joined; media and resources
/// become short placeholders rather than raw base64, and the whole result is capped.
/// </summary>
public static class McpResultShaper
{
    public static string Shape(CallToolResult result, int maxChars)
    {
        var parts = (result.Content ?? [])
            .Select(Describe)
            .Where(part => !string.IsNullOrEmpty(part))
            .ToList();

        // Some servers put their answer only in structuredContent. Keep it as text rather than
        // handing the model an empty result; when text blocks already carry it, don't duplicate it.
        if (parts.Count == 0 && result.StructuredContent is { } structured)
            parts.Add(structured.GetRawText());

        var text = string.Join('\n', parts);

        if (text.Length > maxChars)
            text = text[..maxChars] + "\n...[truncated]";

        return text;
    }

    private static string Describe(ContentBlock block) => block switch
    {
        TextContentBlock text => text.Text ?? string.Empty,
        ImageContentBlock image => $"[image omitted: {image.MimeType ?? "unknown"}, {image.DecodedData.Length} bytes]",
        AudioContentBlock audio => $"[audio omitted: {audio.MimeType ?? "unknown"}, {audio.DecodedData.Length} bytes]",
        ResourceLinkBlock link => $"[resource omitted: {link.Uri}]",
        EmbeddedResourceBlock embedded => DescribeResource(embedded.Resource),
        _ => $"[{block.Type} omitted]"
    };

    private static string DescribeResource(ResourceContents? resource)
    {
        var mime = resource?.MimeType ?? "unknown";
        var bytes = resource switch
        {
            BlobResourceContents blob => blob.DecodedData.Length,
            TextResourceContents text => text.Text is null ? 0 : Encoding.UTF8.GetByteCount(text.Text),
            _ => 0
        };

        return $"[resource omitted: {mime}, {bytes} bytes]";
    }
}
