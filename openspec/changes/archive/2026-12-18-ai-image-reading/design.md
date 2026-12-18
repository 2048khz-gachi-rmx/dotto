# Design

## Context

See `proposal.md` — Why and `specs/image-input/spec.md` for required behavior.

Current constraints that shape the approach:

- `Dotto.Ai` owns its agent loop (`AgentLoopRunner` / `AgentRun`), not `FunctionInvokingChatClient`. A turn is one provider request plus its tool calls; tool results are appended as one `ChatMessage(ChatRole.Tool, ...)`, and `OnTurnCompleted` runs after that message is appended. `AgentRun.Messages` is an immutable array replaced on append; only hook steps mutate the run. See `openspec/specs/agent-loop/spec.md`.
- The bot speaks OpenAI Chat Completions (`AiAgentFactory.CreateChatClient` → `GetChatClient(model).AsIChatClient()`), where a tool message's content is `string` or text parts only: *"For tool messages, only type `text` is supported"*. Anthropic's `tool_result` does accept `image` blocks, but every translation layer to Chat Completions drops or stringifies them. High-level agents that "can see images read by a tool" reach that by the same workaround as this design — opencode's `supportsMediaInToolResult` splits the image out of the tool result and re-sends it as one synthetic user message. So a tool cannot return an image directly; the run conversation must carry it as a user-message image part (`DataContent` → `image_url` with a data URI).
- `AiAgentFactory.CreateChatClient` builds the provider client; tools are `AIFunction`s whose `IToolResult.Text` reaches the model. Scoped tools read per-invocation state through `ContextAccessor`.
- `AiCommandHandler` builds history through `MessageHistorySerializer`, which already emits `content_type` and `size` on `<attachment>` elements; attachments themselves are not sent to the model.
- Sandbox files are read through `ISandbox.EnsureStartedAsync()` → `ISandboxContainer.GetFileAsync(path)` streaming over HTTP. The bot runtime image deliberately installs no ffmpeg/ffprobe (`Dockerfile`: "the bot process never executes them"); ffmpeg/ffprobe live only in the media worker (and in the sandbox image, which is unavailable when `Ai:Sandbox:Enabled=false`).
- `SessionHistoryHooks` serializes the whole run conversation into the session store, so inline image bytes must not leak into stored transcripts.
- `AiSettings` is resolved per interaction. Network/egress and resource guards belong in a startup-bound section like `Ai:Sandbox`.

## Goals / Non-Goals

**Goals:**
- One image pipeline (fetch/read → validate → normalize → budget/dedupe) shared by URL, sandbox, and triggering-attachment entrypoints.
- Images reach the vision-capable model as inline image content on the next request and remain in the run conversation for the rest of the run.
- URL fetching is safe against SSRF and abuse; sandbox reads stay inside the sandbox API with path validation.
- All limits configurable under `Ai:Images`; failures become model-readable tool/prompt text, never crashes.
- Stored session transcripts stay byte-bounded and free of image payloads.

**Non-Goals:**
- Separate vision/OCR sub-model calls or text-description fallbacks.
- Images inside tool-result messages.
- Passing provider-side image URLs instead of bytes.
- Restoring images from forked sessions (text history is restored; image parts are not).
- Audio/video understanding, image generation, or video frame sampling. Animated GIF/WebP/APNG are shown as their first frame only, flagged as animated (Decision 6).
- Caching images across invocations.
- Letting the sandbox fetch URLs or access the bot network.

## Decisions

### Decision 1: Inline image bytes as `DataContent`, not URLs

All accepted images are converted to `DataContent(bytes, mediaType)` and sent inline in the model request.

**Alternatives considered:** `UriContent` (let the provider fetch the URL), or converting images to text descriptions.

**Rationale:** Provider URL fetching is inconsistent across OpenAI-compatible endpoints, Discord CDN URLs are signed/expiring, and sandbox files have no provider-reachable URL. Inline data works for both entrypoints and every OpenAI-compatible chat-completions provider. Text descriptions lose visual detail and add a second model call.

### Decision 2: Deliver tool-loaded images from an `OnTurnCompleted` hook

A new scoped `ImageDeliveryHooks : IAgentLoopHooks` is added to the hook list in `ChatAssistant.RunAsync`. Its `OnTurnCompleted` body reads the pending images from the scoped `ImageInbox` (synchronous), and returns a step that appends one `ChatMessage(ChatRole.User, [TextContent("Images loaded by tools: ..."), DataContent, ...])` to the run before the next request. The step then clears the drained entries. Multiple images loaded during a turn go into one message.

Timing is the reason for this point. `OnToolCallCompleted` runs per call, inside a batch; appending a user message there would place it between the assistant's tool calls and the batch's tool message, which some providers reject. `OnTurnCompleted` runs after the batch's single tool message is appended and before the loop checks stop/answer conditions, so the next request sees the images and the tool-results ordering stays valid. The owned loop also makes this a supported mutation (a `HookStep`), not an internal-workaround.

**Alternatives considered:** returning images from an `AIFunction`; injecting them in a delegating `IChatClient`; having the tool make a separate vision-model call; appending from the tool itself.

**Rationale:** Images are not transportable inside a Chat Completions tool message — that is a limit of the wire format we speak, not of the model. A separate vision call doubles latency/cost and hides the image from the main model. The tool cannot mutate the run directly. A client middleware would work with the loop but adds a second conversation-shaping layer; the hook is the loop's documented extension point and the exact point the spec defines for "tool message appended".

### Decision 3: Tools enqueue images; touch nothing on failure

New scoped `Tools/ImageTools.cs` with UserAssistant-flagged tools:

- `ReadImageFromUrl(string url)` — validates/fetches via the bot HTTP stack, normalizes, reserves budget, enqueues into `ImageInbox`, returns e.g. `Loaded image 'name' (1024x768). It will be visible on your next turn.`
- `ReadImageFromSandbox(string sandboxPath)` — validates path is `/work/...` or `/storage/...` with no `..`/NUL (same rules as `UploadFile`; the sandbox server also enforces containment), lazily starts the sandbox, streams via `GetFileAsync` with a hard byte cap, normalizes, reserves, enqueues.

Failures are reported by throwing `ToolFailureException` with a descriptive message (the loop already turns that into the model-visible tool result). Nothing is enqueued on failure. Duplicate source keys (normalized URL or sandbox path) and per-invocation budget checks live in `ImageInbox`; a duplicate returns a confirmation without re-enqueueing. Image tools are sandbox-backed only for the sandbox variant; the URL variant must remain available when the sandbox is disabled (`SandboxBacked = false`).

### Decision 4: Triggering-message images are attached directly to the initial prompt

`Dotto.Discord` passes image attachment references (URL, filename, content type) for the invoking prefix-command message or the target of the "Ask AI" message command to `AiCommandHandler.Invoke`. The handler loads them through the same image pipeline (reserving from the same invocation budget) and builds the initial user `ChatMessage` with multiple contents: `TextContent(queryXml)` plus each `DataContent` image. This is native user-message image content and needs no hook round-trip.

Failed/rejected or over-budget attachments do not abort: their reasons are appended to the prompt text seen by the model (e.g., an `<image_notes>` element). An attachment-only target message uses a placeholder request text so the invocation is still usable. History messages stay text XML; the existing `content_type` attribute lets the model recognize image URLs and call `ReadImageFromUrl` when a user later refers to an older posted image. The prompt documents this workflow.

**Alternatives considered:** Auto-loading every image attachment in the 30-message history.

**Rationale:** Auto-loading all history images would multiply bandwidth and vision-token cost on every invocation; the triggering image is the common case and is attached automatically. Older images stay on demand via the URL tool.

### Decision 5: Reuse the existing public-address policy, add only redirects

`HttpImageFetcher` reuses the SSRF machinery the MCP client already owns instead of duplicating it:

- `McpAddressPolicy.IsPublic` (Dotto.Ai/Mcp/McpConnectionPolicy.cs:65-99, blocked IPv4 table :33-50, IPv6 "must be inside `2000::/3`" rule :89-99) moves to a neutral home (`Dotto.Ai/Http/PublicAddressPolicy.cs`); the MCP call sites and `McpAddressPolicyTests` follow it.
- `ConnectValidatedAsync` (:231-268) — resolve, refuse if *any* resolved address is non-public, connect the socket to a validated address so DNS cannot rebind between check and connect — becomes a reusable `SocketsHttpHandler` factory next to the policy.
- The streamed byte cap reuses `LimitedReadStream` (McpHttpGuards.cs:78-149) rather than a second counting stream.

The fetcher builds its handler with `AllowAutoRedirect = false`, `UseCookies = false`, no credentials/Authorization, and rejects URI userinfo and non-`http(s)`/non-80-443 targets. Redirects are handled manually (`MaxRedirects`, default 3), resolving each `Location` against the current URI and revalidating every hop. Timeout (`FetchTimeout`, default 15 s) covers headers and body; the download aborts as soon as `Content-Length` or streamed bytes exceed `MaxBytes` (default 5 MiB).

Two deliberate divergences from the MCP rules:

- **Cross-origin redirects are allowed** (each hop re-resolved and revalidated). MCP's `SameOriginRedirectHandler` (McpHttpGuards.cs:161-212) is same-origin only because it carries a server credential; the image fetcher carries none, and Discord CDN → signed CDN hops are routine.
- **Plain `http` on port 80 is allowed**, where user MCP servers must be HTTPS.

**Rationale:** The tool accepts arbitrary URLs from untrusted users/LLM output; without checks it is an SSRF primitive against the bot's host/network and socket sidecar. The address policy and pinned connect already exist and are tested — a second copy would drift.

### Decision 6: Validate bytes bot-side, normalize in the media worker

- Detect format from magic bytes: PNG, JPEG, WebP, GIF. Reject everything else (including SVG and XML/text) regardless of declared `Content-Type`; use the detected media type for `DataContent`.
- Read dimensions header-side (PNG IHDR, JPEG SOF, WebP VP8X, GIF logical screen) and reject absurd pixel counts (`MaxSourcePixels`, default 50 MP) with no decode and no round trip.
- If the image is within `MaxDimension` (default 2048, longest edge), within `MaxBytes`, and not animated, pass the original bytes through untouched — the fast path for typical Discord images.
- Otherwise the bot ships the bytes to the media worker through a new `IMediaWorkerClient.NormalizeImageAsync` and a `/image/normalize` route modelled on `compress_endpoint` (media-worker/server.py:198-286): required `Content-Length`, 413 over cap, process-slot semaphore, scratch directory with TTL cleanup, idle timeout. The worker runs ffmpeg with a scale-to-fit filter (keep PNG/JPEG; normalize WebP and animation to PNG) and reports `IsAnimated` plus the frame count in response headers.
- **Animated images (GIF, animated WebP, APNG) always take this path**, even when small: the model can only take a still, so the worker extracts the first frame to PNG. The bot then labels the image as animated wherever it is shown to the model — tool result text and `<image_notes>` for triggering attachments, e.g. *"`cat.gif` is animated (N frames); you are looking at the first frame."* The flag comes from the probe, not the file extension.
- Normalized output must also fit `MaxBytes`; oversized results are rejected with a descriptive error.

**Rationale:** Unpatched ffmpeg is the single largest attack surface in this pipeline, so it must not run in the bot process at all — and in this deployment it cannot: the runtime image installs neither ffmpeg nor ffprobe, and the sandbox is optional. The worker already owns the hostile-bytes surface, process slots, scratch cleanup, and timeouts for yt-dlp/ffmpeg. Bot-side validation stays cheap and decode-free, which keeps the common case free of both a transcode and a network hop.

### Decision 7: Configurable `ImageOptions` bound to `Ai:Images`

Add a startup-bound `ImageOptions` class following the `SandboxOptions` pattern (`.BindConfiguration("Ai:Images")`, `ValidateDataAnnotations().ValidateOnStart()`, plus `ConfigurationOptionSchema` so `/config` can see it):

| Property | Default |
|---|---|
| `MaxBytes` | 5 MiB |
| `MaxDimension` | 2048 px (longest edge) |
| `MaxImagesPerInvocation` | 4 (includes triggering attachments) |
| `MaxSourcePixels` | 50,000,000 |
| `FetchTimeout` | 15 s |
| `MaxRedirects` | 3 |

Triggering attachments and tool loads share the scoped invocation budget in `ImageInbox`. Keeping these startup-bound prevents a guild/channel override from raising egress or memory limits for the shared bot process.

### Decision 8: Stored session transcripts omit image bytes

`SessionHistoryHooks` continues to serialize the run conversation, but image payloads are stripped first: each image `DataContent` part becomes a short text placeholder (source label and media type) before `SessionHistorySerializer` runs. Text and tool-call structure are unchanged. Forks therefore restore the conversation without the original images; the fork prompt and model behavior are expected to work from the text history.

**Rationale:** Inline images base64-encode into the stored transcript and overview, producing multi-megabyte rows per session for no diagnostic value. The image tool can re-load a URL or sandbox path if a later run still needs it.

### Decision 9: Prompt update documents the new entrypoints

Update `Resources/ChatAssistant.liquid` to list `ReadImageFromUrl` and `ReadImageFromSandbox` in the tool section, explain that loaded images become visible on the next turn (no need to repeat calls), that images attached to the triggering prompt are already visible, that image URLs from `<attachment>` history entries can be passed to `ReadImageFromUrl`, and that an image reported as animated is only its first frame.

## Risks / Trade-offs

- **[Risk] Configured model does not support image input** → Mitigation: operator must configure a vision-capable model; failures surface as provider errors to the caller. Prompt/tools do not silently degrade to guessing.
- **[Risk] Vision token/cost amplification from images and repeated turns** → Mitigation: dimension cap, per-invocation count, dedupe, triggering-only auto-attach, explicit prompt note not to re-read the same image.
- **[Risk] SSRF via redirects/DNS rebinding** → Mitigation: revalidate every hop, connect to validated IP with pinned host, no cookies/auth, size/time caps; unit tests for private/mapped addresses.
- **[Risk] Hostile image bytes parsed by ffmpeg** → Mitigation: bot-side sniff and header-only dimension read before anything is shipped; only the media worker decodes, under its process slot, scratch TTL, timeout and size caps. The bot process never executes ffmpeg.
- **[Risk] Discord attachment URLs expire** → Mitigation: history URLs are fetched on demand while fresh; expired URLs return a text error and the user can repost.
- **[Risk] Images bloat stored sessions/overviews and forked restores** → Mitigation: transcript serializer strips image bytes to placeholders (Decision 8); images are re-loadable from their source key.
- **[Risk] Media worker unavailable while an image needs normalizing** → Mitigation: the fast path (within limits, not animated) needs no worker at all; when normalization is required and the worker is down, the tool reports a text error instead of passing invalid bytes through. Session runs already require the worker for downloads.
- **[Risk] Base64/request memory spikes** → Mitigation: defaults cap total loaded bytes (4 × 5 MiB); inbox clears after delivery.

## Migration Plan

No data migration or schema changes. Deploy the updated bot with optional `Ai:Images` configuration (defaults apply if absent). Rollback is removing the new tools/hook registration and configuration; no persisted state is created.
