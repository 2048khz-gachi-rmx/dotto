using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.Base;

/// <summary>
/// The stored form of a conversation. MEAI's own JSON converter writes roles, contents and tool
/// calls, which is what makes a restored session send the same shapes the provider originally saw.
/// </summary>
internal static class SessionHistorySerializer
{
    /// <summary>
    /// What an image's bytes become in the stored conversation. The data URI is megabytes of
    /// base64 that the session row must not carry, and a restored session only needs to know that
    /// it saw an image of that kind.
    /// </summary>
    internal const string ImagePlaceholder = "[image omitted from stored history]";

    public static string Serialize(IEnumerable<ChatMessage> messages) =>
        JsonSerializer.Serialize(StripImages(messages).ToList(), AIJsonUtilities.DefaultOptions);

    /// <summary>False for anything unreadable: a fork fails cleanly rather than restoring a fragment.</summary>
    public static bool TryDeserialize(string data, out ImmutableArray<ChatMessage> messages)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<List<ChatMessage>>(
                NormalizeDiscriminatorOrder(data), AIJsonUtilities.DefaultOptions);
            messages = parsed is null ? [] : [.. parsed];
            return messages.Length > 0;
        }
        catch (JsonException)
        {
            messages = [];
            return false;
        }
    }

    /// <summary>
    /// PostgreSQL jsonb stores object keys in its own order, moving STJ's polymorphic <c>$type</c>
    /// discriminator away from the front where the deserializer requires it. Rewrite the tree with
    /// each <c>$type</c> property first before deserializing.
    /// </summary>
    private static string NormalizeDiscriminatorOrder(string data)
    {
        using var document = JsonDocument.Parse(data);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteWithDiscriminatorFirst(writer, document.RootElement);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteWithDiscriminatorFirst(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                if (element.TryGetProperty("$type", out var discriminator))
                {
                    writer.WritePropertyName("$type");
                    WriteWithDiscriminatorFirst(writer, discriminator);
                }
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("$type"))
                        continue;
                    writer.WritePropertyName(property.Name);
                    WriteWithDiscriminatorFirst(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteWithDiscriminatorFirst(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// Every image content replaced by a short text placeholder, keeping the role and the rest of
    /// the message intact. Returns the input unchanged when there is nothing to strip.
    /// </summary>
    internal static IEnumerable<ChatMessage> StripImages(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (!message.Contents.OfType<DataContent>().Any())
            {
                yield return message;
                continue;
            }

            var contents = message.Contents
                .Select(content => content is DataContent data
                    ? new TextContent($"{ImagePlaceholder} ({data.MediaType})")
                    : content)
                .ToList();

            yield return new ChatMessage(message.Role, contents)
            {
                AdditionalProperties = message.AdditionalProperties,
                AuthorName = message.AuthorName
            };
        }
    }
}
