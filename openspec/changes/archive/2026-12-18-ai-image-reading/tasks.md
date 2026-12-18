# Tasks

## 1. Image Options and Core Pipeline

- [x] 1.1 Add `ImageOptions` (defaults: `MaxBytes` 5 MiB, `MaxDimension` 2048, `MaxImagesPerInvocation` 4, `MaxSourcePixels` 50 MP, `FetchTimeout` 15 s, `MaxRedirects` 3) bound to `Ai:Images` with validation, a `ConfigurationOptionSchema` registration, and startup binding in `Dotto.Ai/DependencyInjection.cs`; verify invalid values fail startup validation and defaults are used when the section is absent
- [x] 1.2 Implement byte-level image format detection for PNG, JPEG, WebP, and GIF (magic bytes, ignore declared content type) with rejection of SVG and non-image data; add unit tests covering each accepted format plus HTML, SVG, and truncated input
- [x] 1.3 Implement bot-side, decode-free image probing: magic-byte format detection plus header-only dimensions (PNG IHDR, JPEG SOF, WebP VP8X, GIF screen) and the pass-through decision (within limits and not animated → original bytes); add tests covering each format, truncated headers, the pixel cap, and the pass-through path
- [x] 1.4 Add `NormalizeImageAsync` to `IMediaWorkerClient` (`Dotto.MediaWorker`) plus `/image/normalize` in `media-worker/server.py` + `worker.py`, modelled on `compress_endpoint`: required `Content-Length`, 413 over cap, process-slot semaphore, scratch TTL cleanup, idle timeout, ffmpeg scale-to-fit (PNG→PNG, JPEG→JPEG, WebP/animation→PNG first frame), `IsAnimated`/frame-count headers; add worker tests for scale, first frame, and animated reporting
- [x] 1.5 Implement the unified image loading pipeline that sniffs, probes, normalizes only when needed, enforces limits, and produces a labeled `DataContent` result plus animation notes; add unit tests verifying each rejection path returns a descriptive error and no content

## 2. Safe URL Image Fetcher

- [x] 2.1 Move `McpAddressPolicy.IsPublic` and the validated-connect handler out of `Dotto.Ai/Mcp` into a neutral `Dotto.Ai/Http/` home, update the MCP call sites and `McpAddressPolicyTests`, and add representative-address tests for each blocked IP range plus public addresses
- [x] 2.2 Implement `HttpImageFetcher` with the reused validated-connect handler (`AllowAutoRedirect = false`, no cookies/auth), scheme/port restriction to `http`/`https` on 80/443, manual cross-origin redirect loop revalidating every hop, `FetchTimeout`, and a streamed byte cap built on the existing `LimitedReadStream`; add tests with a fake handler/resolver for private target rejection, redirect-to-private rejection, oversized response abort, timeout, and successful public fetch
- [x] 2.3 Connect the fetcher to the image loading pipeline and verify fetch failures become model-readable text errors with no leaked headers/credentials

## 3. Image Inbox and Delivery Hook

- [x] 3.1 Implement scoped `ImageInbox` with pending queue, source-key deduplication (normalized URL / sandbox path), invocation budget reservation (shared with triggering attachments), and drain-after-delivery; add unit tests for duplicate reads, budget exceeded, and drain behavior
- [x] 3.2 Implement scoped `ImageDeliveryHooks : IAgentLoopHooks`: `OnTurnCompleted` drains the inbox and returns a step appending one user `ChatMessage` with batch `DataContent` parts; append nothing on an empty inbox; keep the drained images out of the inbox after the step; add tests with a real `AgentRun`/fake loop path verifying the appended message contents, batching, empty pass-through, and no duplicate append
- [x] 3.3 Register `ImageDeliveryHooks` in `ChatAssistant.RunAsync` after the fork/steering blocks that replace or append messages, and verify hook ordering leaves the tool message before the injected image message; add a test that runs the hook list in order and asserts the image message follows the tool message

## 4. Image Tools

- [x] 4.1 Implement `ReadImageFromUrl` in new `Tools/ImageTools.cs` using the URL fetcher/pipeline, reservation, and dedupe, returning confirmation text on success and throwing `ToolFailureException` without enqueueing on failure; flag it `SandboxBacked = false`; add unit tests for success, non-image response, blocked URL, and duplicate read
- [x] 4.2 Implement `ReadImageFromSandbox` in `Tools/ImageTools.cs` validating `/work/` or `/storage/` paths with no `..`/NUL, lazily starting the sandbox, streaming via `GetFileAsync` with byte cap, normalizing, reserving, and enqueueing; add unit tests with a fake sandbox container for success, path traversal, missing file, oversized file, and sandbox-start failure
- [x] 4.3 Register `ImageTools` as scoped in `Dotto.Ai/DependencyInjection.cs` and add it to `AiAgentFactory.ToolClasses`; verify the UserAssistant tool list exposes both tools, the URL tool survives `Ai:Sandbox:Enabled=false`, and DI resolves the class in a scope

## 5. Triggering Message Attachments and Prompt

- [x] 5.1 Implement a shared triggering-attachment loader in `Dotto.Ai` that reserves budget, loads/normalizes images into `DataContent`, and returns the resulting initial user `ChatMessage` contents plus model-readable failure and animation notes for rejected/over-limit/animated attachments; add unit tests for valid images, failure notes, animation notes, and attachment-only input
- [x] 5.2 Update `AiCommandHandler.Invoke` and the Discord invocation paths (`TextCommand` message attachments and `ApplicationCommand` "Ask AI" target message attachments) to pass attachment references, use a placeholder request for attachment-only target messages, and build the initial prompt with image parts and notes; add handler tests verifying image content parts, omission notes, and attachment-only invocation
- [x] 5.3 Strip image payloads from stored session history: `SessionHistoryHooks` (or the serializer it calls) replaces each image `DataContent` with a short text placeholder carrying the source label/media type before `SessionHistorySerializer.Serialize`; add tests verifying a run with an image stores no base64 payload and still restores its text history
- [x] 5.4 Update `Dotto.Ai/Resources/ChatAssistant.liquid` to document `ReadImageFromUrl`, `ReadImageFromSandbox`, that loaded images appear next turn without re-reading, that triggering-prompt images are already visible, that image URLs from history `<attachment>` entries can be read, and that an image reported as animated shows only its first frame; verify prompt rendering includes the new guidance and note the image pipeline in `Dotto.Ai/FEATURE.md`

## 6. Integration Verification

- [x] 6.1 Run `dotnet build Dotto.sln` and the new image-input test suite; verify all tests pass and no existing AI tests regress
- [x] 6.2 Verify an end-to-end scoped invocation with a fake inner `IChatClient`: a triggering image appears in the initial request, a tool call to `ReadImageFromSandbox`/`ReadImageFromUrl` causes the image to be appended after the tool message, and the image remains in the following request's conversation
