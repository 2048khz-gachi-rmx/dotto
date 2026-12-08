# Tasks

Rewritten against the owned loop: the `DelegatingChatClient`/`SteeringInbox`/`TurnTrackerChatClient`
design this change originally proposed is gone (`openspec/changes/agent-loop/`). Steering is now a
queue plus a hook over `IAgentLoopHooks`, and the registry is the only cross-scope state.

## 1. Settings

- [x] 1.1 `SteeringSettings` with a single `Enabled` (default `true`) as `AiSettings.ChatAssistant.Steering` — `Dotto.Ai/Settings/AiSettings.cs:52`, resolved per interaction scope through `dynamic-config`; covered by `Dotto.Tests/UnitTests/Ai/AiSettingsResolutionTests.cs`
- [x] 1.2 Expose the resolved switch to the prompt as `SteeringEnabled` (`Dotto.Ai/Agents/ChatAssistant/ChatAssistant.cs:315`), so the disclosure paragraph and the hook are switched by the same value

## 2. Queue and registry

- [x] 2.1 `SteeringQueue` — `Dotto.Ai/AgentLoop/SteeringQueue.cs`: a `ConcurrentQueue<ChatMessage>`; `EnqueueFrom(authorName, text)` builds the `<system><message user="…"><content>…</content></message></system>` user-role envelope, and `DrainAll()` returns every pending message in arrival order as one batch
- [x] 2.2 Singleton `SteeringRegistry` — `Dotto.Ai/Agents/Hooks/SteeringRegistry.cs`: channel → linked list of queues behind one lock, `Register` returns an `IDisposable` that removes only its own node, `TrySteer` fans out to every queue in the channel and returns `false` when none is registered
- [x] 2.3 Registry tests — `Dotto.Tests/UnitTests/Ai/SessionHistoryTests.cs:137` (`SteeringRegistryTests`): nothing before a run registers, delivery while registered, nothing after disposal, both runs in one channel receive it, and a run in another channel does not

## 3. Injection into the run

- [x] 3.1 `SteeringHooks.OnRequest` — `Dotto.Ai/Agents/Hooks/SteeringHooks.cs`: returns `Hook.Sync(mutable => mutable.AppendRange(queue.DrainAll()))`, drained inside the step rather than the body so a message arriving between the two phases still reaches that request
- [x] 3.2 Register the queue and the hook in `ChatAssistant.Invoke` — `Dotto.Ai/Agents/ChatAssistant/ChatAssistant.cs:82-105`: `using var registration` covers every exit path, the steering hook is added after `ForkHooks` (a fork replaces the conversation, so drain-after-fork is required), and no hook is added when steering is disabled
- [x] 3.3 Hook tests — `Dotto.Tests/UnitTests/Ai/AgentLoopTests.cs:216 SteeringReachesTheNextRequestWhileToolsKeepTheLoopGoing` and `:246 SteeringAfterTheAnswerDoesNotForceAnotherTurn`

## 4. The Discord-side listener

- [x] 4.1 `AiSteeringProcessor : IGatewayEventProcessor<Message>` — `Dotto.Discord/Commands/Ai/AiSteeringProcessor.cs`: skips bot authors, messages carrying interaction metadata and whitespace content, trims the rest and offers it to `registry.TrySteer(channelId, authorName, text)`; picked up by the coordinator's reflection discovery like every other processor
- [x] 4.2 Confirm prefix text commands are not filtered: they are ordinary human messages with no interaction metadata, so they steer like any other chat (see the spec's "A text command is ordinary chat" scenario)

## 5. Prompt disclosure

- [x] 5.1 Steering paragraph in `Dotto.Ai/Resources/ChatAssistant.liquid:36`, gated on `SteeringEnabled`: messages may arrive mid-run, they come as a user message holding a `<system>` envelope after the turn's tool results, they are user input rather than tool output, newest instruction wins on conflict

## 6. Verification

- [x] 6.1 Full suite green, including the steering tests above
- [x] 6.2 Manual: a long `/ai` run steered by its caller and by a second guild member; a bot message did not steer; a message sent after the answer changed nothing
- [x] 6.3 Manual: `Ai:ChatAssistant:Steering:Enabled=false` through `/config` removed the prompt paragraph and stopped messages from affecting runs in that scope, then the override was removed

## Known gaps

- `AiSteeringProcessor` has no unit tests of its own (the filter is three lines and the registry is covered); the quadratic `Channel.Remove`/`_channels.TryRemove` pair can drop a queue registered in the window between them — see `Dotto.Ai/Agents/Hooks/SteeringRegistry.cs:44-48`.
- `Dotto.Ai/FEATURE.md` has no steering section yet.
