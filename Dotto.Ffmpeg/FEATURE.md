## Compression

Video compression via ffmpeg with VP9 and AV1. Supports reaction-based message control on auto-compressed replies.

### Architecture

```
Dotto.Ffmpeg.Contracts (interfaces)
  └── Dotto.Ffmpeg (implementations)
        └── WorkerCompressionStrategy ← IVideoCompressorStrategy, forwards the stream to the media worker
              └── Dotto.MediaWorker
                    └── IMediaWorkerClient ← HTTP client for probe/download/compress on the private media bridge
                          └── Dotto.Application
                                └── VideoCompressionService ← resolves strategy by key, delegates compression
                                      └── Dotto.Discord
                                            ├── CompressCommandHandler ← downloads video, compresses, builds response
                                            ├── Commands/Compress/ApplicationCommand.cs ← /compress slash + context menus
                                            ├── Commands/Compress/TextCommand.cs ← .compress prefix command
                                            ├── Commands/Compress/AutoVideoCompressor ← auto-compress event processor
                                            └── Commands/Compress/AutoCompressReactionProcessor ← reaction handler for auto-compress replies
                                                  ├── Services/ReactionManager ← generic session tracker for reaction-based workflows
                                                  └── EventHandlers/MessageReactionHandlerCoordinator ← dispatches reaction events to scoped processors
```

### Worker Transport

ffmpeg never runs in the bot process. `WorkerCompressionStrategy` sends the input stream to the
media worker (`PUT /compress?method=...`) and maps the returned stream/headers back onto
`CompressionResult`. The worker spools the input to its tmpfs (two-pass VP9 reads it twice),
runs ffmpeg in its own process group, and streams the encoded file back with `Content-Length`,
original size, compressed size and extension headers. The bot passes the response stream
straight to `AttachmentProperties`; it is forward-only and must not be rewound.

`Dotto.MediaWorker` is configured by `MediaWorker:BaseUrl`, which is required and validated at
startup. Without a worker the bot refuses to start rather than falling back to a local ffmpeg.
See `media-worker/README.md` for the worker API and deployment.
### Compression Strategies

Strategies are registered as keyed scoped services by `CompressionMethod` enum:

- `CompressionMethod.Vp9` → `WorkerCompressionStrategy` (worker-side 2-pass VP9 + Opus audio)
- `CompressionMethod.Av1` → `WorkerCompressionStrategy` (worker-side single-pass SVT-AV1 + Opus audio)

One strategy class covers both methods; the keyed `CompressionMethod` selects the codec the
worker runs. `CompressionResult` includes an `Extension` field (`.webm` for VP9, `.mp4` for AV1).
`VideoCompressionService` resolves the strategy by key and `CompressCommandHandler` uses
`result.Extension` for output filenames.

### Compression Commands

| Command | Type | Description                                                                                    |
|---------|------|------------------------------------------------------------------------------------------------|
| `/compress` | Slash | Compress a video attachment; `attachment` (required) + `format` (vp9/av1, default from config) |
| `Compress` | Context menu | Compress video attachments from target message                                                 |
| `Compress (private)` | Context menu | Same as Compress but ephemeral                                                                 |
| `.compress` | Prefix | Compress video attachments from the invoking message; optional `format` parameter              |

All commands use `CompressCommandHandler` which downloads each video URL, compresses via `VideoCompressionService`, and returns a `CompressMediaResult<T>` with attachments and size comparison text.

### Thresholds

Configured under `Compress.Thresholds` in `appsettings.json`:

- `NeverCompressRatio` (0.90): skip if compressed size is >90% of original
- `AlwaysCompressRatio` (0.50): compress regardless of minimum saving if ratio is ≤50%
- `MinimumSavingBytes` (1048576 = 1MB): skip if savings are below 1MB (unless ratio ≤ `AlwaysCompressRatio`)

Thresholds are applied by `CompressCommandHandler.CreateMessage` when `applyThresholds` is true. The `/compress` and `.compress` commands currently pass `false` for `applyThresholds`.

### Temp File Lifecycle

1. The worker spools the uploaded input under its tmpfs `/work/tmp/compress_*`
2. It runs the ffmpeg argv (VP9 also writes 2-pass log files there) in its own process group
3. It streams the encoded file back and removes the whole scratch directory in `finally`
4. The bot writes no ffmpeg input/output/pass-log files; the response stream is disposed after the
   Discord message is sent (`CompressMediaResult` is async-disposable)

### Reaction-Based Message Control

After `AutoVideoCompressor` replies with a compressed video, it adds 👍 and 🖕 reactions (1% chance of `<:ouse:1164630871589003326>` instead of 🖕) and tracks the session via `ReactionManager`. The original message author can react to control the messages:

| Reaction | Action |
|----------|--------|
| 👍 | Delete the original message, remove all control reactions from the bot reply |
| 🖕 or ouse | Delete the bot reply message |

**ReactionManager** (`Dotto.Discord/Services/ReactionManager.cs`) is a generic singleton that tracks reaction sessions keyed by bot reply message ID. It stores `ReactionSession` records (original message ID, bot reply ID, original author ID, channel ID, 6-hour TTL expiry). Subscribers call `TrackMessage` to register and `TryGetSession`/`RemoveSession` to consume. It has no knowledge of compression or actions — it only manages session lifecycle.

**MessageReactionHandlerCoordinator** (`Dotto.Discord/EventHandlers/`) implements `IMessageReactionAddGatewayHandler`. Follows the same pattern as `MessageCreateHandlerCoordinator`: discovers `IGatewayEventProcessor<MessageReactionAddEventArgs>` via `AppDomain` reflection, resolves from scope, runs concurrently. Requires `GatewayIntents.GuildMessageReactions | GatewayIntents.DirectMessageReactions` in `Startup.cs`.

**AutoCompressReactionProcessor** (`Dotto.Discord/Commands/Compress/`) implements `IGatewayEventProcessor<MessageReactionAddEventArgs>`. On each reaction event it checks if the reacted message is tracked, validates the user is the original author, and executes the appropriate action. Bot reactions are ignored.

Reaction flow:
```
User posts video → AutoVideoCompressor compresses → replies with compressed video + 👍/🖕 reactions
                                                         ↓
                                                  reactionManager.TrackMessage(originalId, replyId, authorId, channelId)

User reacts 👍 → MessageReactionAdd event → MessageReactionHandlerCoordinator
                                                ↓
                                         AutoCompressReactionProcessor
                                                ↓
                                         ReactionManager.TryGetSession() → check TTL
                                                ↓
                                         IsAuthorized? (original author only, no admin check yet)
                                                ↓
                                         Delete original message + remove all control reactions

User reacts 🖕 or ouse → same flow → delete bot reply message
```

## Quirks & Gotchas

- **Compression scratch space** lives entirely in the worker: the input is spooled under its tmpfs `/work`, ffmpeg runs there in its own process group, and the whole scratch directory is removed when the request ends. The bot writes no ffmpeg files; a non-seekable input with unknown length is the one exception - the worker client spools it to a bot-owned temp file (removed after the request) to learn its `Content-Length`.
- **`CompressCommandHandler`** streams attachment downloads with `HttpCompletionOption.ResponseHeadersRead` so the input is never buffered in memory, creates new `HttpClient` instances per video (not injected) — matches the pre-existing pattern in the codebase, and appends failed-encode diagnostics to the reply content instead of attaching nothing silently.
- **Reaction emoji duplication**: `AutoVideoCompressor` defines emojis to add (`_thumbsUp`, `_middleFinger`, `_ouse`) and `AutoCompressReactionProcessor` defines separate arrays to recognize them (`AcceptEmojis`, `RejectEmojis`). Changing an emoji requires updating both files. The ouse emoji (`ouse`, `1164630871589003326`) is hardcoded in both places with a TODO to unhardcode later.
- **Reaction tracking is best-effort**: `AutoVideoCompressor` wraps reaction tracking in a bare `catch` block to avoid disrupting the compression flow if tracking fails.
- **Admin check is stubbed**: `AutoCompressReactionProcessor.IsAuthorized` only allows the original message author to trigger actions. Admin check (via guild member lookup) is not implemented yet.

## TODO

- **Unhardcode reaction emojis**: The ouse emoji (`ouse`, `1164630871589003326`) is hardcoded in both `AutoVideoCompressor` and `AutoCompressReactionProcessor`. Consolidate into a shared settings object (e.g., `CompressionReactionSettings`) bound from `appsettings.json`, injected into both classes. This would also resolve the emoji duplication issue.
- **Implement admin check for reactions**: `AutoCompressReactionProcessor.IsAuthorized` currently only allows the original message author. Add guild member admin/role check so admins can also trigger actions on other users' messages.
