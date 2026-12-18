## Why

The `/ai` assistant currently sends only text to the chat model. Discord message attachments are exposed to the model only as `<attachment ...>` XML in the history, and files produced inside the sandbox can only be uploaded back to Discord. Even with a vision-capable model configured, the assistant cannot see any image: questions about a user-posted image or an image it just generated fail.

## What Changes

- Add a bot-side image input pipeline in `Dotto.Ai` that turns image bytes into `DataContent` parts and appends them to the run's conversation, so the model sees the actual image on its next request and in later turns of the same run.
- Add `ReadImageFromUrl` tool: fetches an image from a public `http(s)` URL using the bot's own HTTP stack (not the sandbox), with SSRF protection. Covers images posted in Discord chat (the history XML already carries their URLs) and arbitrary public image URLs.
- Add `ReadImageFromSandbox` tool: reads an image from a `/work/...` or `/storage/...` path through the sandbox file API and feeds it to the model. Covers images the assistant creates or downloads in the sandbox and needs to inspect before further editing or uploading.
- Automatically attach images from the message that triggered the invocation (prefix-command message or the target of the "Ask AI" message command) to the initial user prompt.
- Validate, limit, and normalize images before they reach the model: raster formats only (PNG/JPEG/WebP/GIF), byte/dimension/count limits, fetch timeout, per-invocation deduplication, media-worker downscale/re-encode only when needed (animated images always, shown as their first frame and flagged as animated), and a configurable `Ai:Images` settings section.
- Update the ChatAssistant prompt to describe the new image tools and how history attachment URLs can be read.
- Add tests for URL safety checks, sandbox path validation, limits, and image delivery into the run conversation.

## Capabilities

### New Capabilities
- `image-input`: Reading, validating, normalizing, and delivering images to the chat assistant from public URLs, sandbox files, and images attached to the triggering Discord message.

### Modified Capabilities
- *(None — no existing specs are affected)*

## Impact

- **Dotto.Ai**: new image services (`Images/` directory: URL fetcher, sandbox reader, normalizer, scoped image inbox), new `Tools/ImageTools.cs`, per-run image state on `ChatAssistantContext`, an `OnToolCallCompleted`/`OnRequest` hook in the owned agent loop that appends loaded images to `AgentRun.Messages`, `AiSettings`/`ImageOptions`, updated `Resources/ChatAssistant.liquid`.
- **Dotto.MediaWorker** + **media-worker**: new `NormalizeImageAsync` client method and `/image/normalize` worker route (ffmpeg scale-to-fit, first frame for animation, `IsAnimated`/frame-count headers). `Dotto.Ai` gains a project reference to `Dotto.MediaWorker` (today it only sees downloader interfaces).
- **Dotto.Ai/Mcp**: the public-address policy and validated-connect handler move to a neutral home shared with the image fetcher.
- **Dotto.Discord**: `AiCommandHandler` and `Commands/Ai/*` pass the invoking/target message's image attachments into the invocation and preload them into the prompt. History serialization already emits `content_type` on attachments, so image URLs are recognizable to the model.
- **appsettings**: new `Ai:Images` configuration section with limits.
- **Tests**: new tests in `Dotto.Tests` for image input behavior; worker-side tests for the normalize route.
- No new external services or model dependency; reuses the bot's existing HTTP stack, the media worker, and the sandbox API.
