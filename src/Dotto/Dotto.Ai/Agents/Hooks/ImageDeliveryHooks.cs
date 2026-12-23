using Dotto.Ai.AgentLoop;
using Dotto.Ai.Images;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Delivers images a tool loaded during the turn that just finished.
/// <para>
/// The image cannot be part of the tool result — that message carries text only — so it is appended
/// as its own user message immediately after it, which is the next thing the model reads.
/// </para>
/// </summary>
public sealed class ImageDeliveryHooks(ImageInbox inbox) : IAgentLoopHooks
{
    public HookStep? OnTurnCompleted(IReadOnlyAgentRun run, CancellationToken ct)
    {
        // Nothing pending: the empty case must not add a message, or every turn would.
        if (inbox.Pending.Count == 0)
            return null;

        return Hook.Sync(mutable =>
        {
            var images = inbox.Drain();
            if (images.Count > 0)
                mutable.Append(ImageMessages.Build(images));
        });
    }
}
