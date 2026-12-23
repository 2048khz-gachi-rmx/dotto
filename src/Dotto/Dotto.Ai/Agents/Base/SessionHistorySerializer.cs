using System.Collections.Immutable;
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
            var parsed = JsonSerializer.Deserialize<List<ChatMessage>>(data, AIJsonUtilities.DefaultOptions);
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
