using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.Base;

/// <summary>
/// Rules for turning a stored conversation into context for a new run: the stored leading system
/// prompt is dropped (the new run supplies today's), and a trailing assistant message that asks for
/// tools which never ran is dropped so providers do not reject a dangling call.
/// </summary>
public static class StoredConversation
{
    public static ImmutableArray<ChatMessage> Restore(ImmutableArray<ChatMessage> stored)
    {
        return stored.Length == 0
            ? stored
            : StoredConversation.DropTrailingToolCall(DropLeadingSystem(stored));
    }

    private static ImmutableArray<ChatMessage> DropLeadingSystem(ImmutableArray<ChatMessage> stored) =>
        stored[0].Role == ChatRole.System ? stored[1..] : stored;

    private static ImmutableArray<ChatMessage> DropTrailingToolCall(ImmutableArray<ChatMessage> history) =>
        history.Length > 0
        && history[^1].Role == ChatRole.Assistant
        && history[^1].Contents.OfType<FunctionCallContent>().Any()
            ? history[..^1]
            : history;
}
