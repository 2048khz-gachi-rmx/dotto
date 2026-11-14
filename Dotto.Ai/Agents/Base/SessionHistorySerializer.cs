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
    public static string Serialize(IEnumerable<ChatMessage> messages) =>
        JsonSerializer.Serialize(messages.ToList(), AIJsonUtilities.DefaultOptions);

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
}
