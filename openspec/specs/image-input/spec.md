# image-input Specification

## Purpose

Lets the chat assistant actually see raster images — ones posted in Discord, referenced by public URLs, or produced/read inside its session sandbox — by loading them into the model conversation as image content with bounded size, count, and fetch safety.

## Requirements

### Requirement: Read Image from a Public URL

The assistant SHALL expose a `ReadImageFromUrl` tool that fetches a raster image from a public `http(s)` URL using the bot's own HTTP stack, never the sandbox, and makes that image visible to the model. On success it SHALL return a short text confirmation; on failure it SHALL return a text error and make no image visible.

#### Scenario: Image URL from Discord history is read

- **WHEN** the model sees an `<attachment url="...">` for an image in the chat history and calls `ReadImageFromUrl` with that URL
- **THEN** the tool fetches the image and returns a text confirmation, and the image is shown to the model on its next turn

#### Scenario: Non-image URL returns an error

- **WHEN** the model calls `ReadImageFromUrl` with a URL that returns `text/html` or a non-image body
- **THEN** the tool returns a descriptive text error and does not add any image to the conversation

### Requirement: Read Image from the Sandbox

The assistant SHALL expose a `ReadImageFromSandbox` tool that reads an image file at a sandbox-relative `/work/...` or `/storage/...` path through the sandbox file API and makes it visible to the model. Paths outside those prefixes or containing `..` SHALL be rejected, missing files SHALL return a text error, and the sandbox SHALL start lazily only when the tool is called.

#### Scenario: Assistant inspects an image it created

- **WHEN** the model generated `/work/outputs/chart.png` and calls `ReadImageFromSandbox` with that path
- **THEN** the tool streams the file out of the sandbox and the image is shown to the model on its next turn

#### Scenario: Path traversal is rejected

- **WHEN** the model calls `ReadImageFromSandbox` with `/work/../../etc/passwd` or `/etc/passwd`
- **THEN** the tool returns an invalid-path error and reads no sandbox file

#### Scenario: Missing sandbox file

- **WHEN** the model calls `ReadImageFromSandbox` with a valid path that does not exist
- **THEN** the tool returns a not-found error and adds no image

### Requirement: URL Fetch Safety

Bot-side URL fetching SHALL accept only `http` and `https` on ports 80/443, and SHALL reject URI userinfo. It SHALL send no bot credentials or cookies.

It SHALL limit redirects, elapsed time, and response bytes, and SHALL reuse the existing public-address policy and pinned-address connect rather than a second implementation. Hosts SHALL be refused when they resolve to loopback, private, link-local, carrier-grade NAT, multicast, unspecified, or reserved addresses — at every redirect hop. Cross-origin redirects MAY be followed as long as each hop is revalidated.

#### Scenario: Private network target is blocked

- **WHEN** the model calls `ReadImageFromUrl` with a URL whose host resolves to `127.0.0.1`, an RFC 1918 address, or a link-local/metadata address
- **THEN** the request is rejected without making an HTTP connection and the tool returns an error

#### Scenario: Redirect to private target is blocked

- **WHEN** a public URL responds with a redirect to a URL that resolves to a private address
- **THEN** the redirect is refused and no image is loaded

#### Scenario: Oversized response is aborted

- **WHEN** the remote server streams more bytes than the configured maximum image size
- **THEN** the download is aborted and the tool returns a size-limit error

### Requirement: Image Format Validation

Only raster PNG, JPEG, WebP, and GIF images SHALL be accepted. The system SHALL verify the actual bytes (not only the declared `Content-Type`), SHALL reject SVG, non-image data, and undecodable images, and SHALL never pass invalid data to the model.

#### Scenario: Declared image with non-image bytes

- **WHEN** a remote response declares `Content-Type: image/png` but the bytes are HTML or another non-image format
- **THEN** the tool returns an unsupported-image error and adds no image

#### Scenario: SVG is rejected

- **WHEN** the model tries to load an SVG image
- **THEN** the tool returns an unsupported-format error and adds no image

### Requirement: Image Size, Count, Normalization, and Animation Limits

The system SHALL enforce configurable limits under `Ai:Images` for maximum input bytes, maximum image dimensions, and maximum images per invocation (and per triggering message). Images exceeding the byte limit SHALL be rejected with a descriptive error.

Images SHALL be passed through unchanged when they are within every limit and are not animated. Images exceeding the dimension limit SHALL be downscaled/re-encoded by the media worker, never in the bot process; when the worker is unavailable the load SHALL fail rather than send unnormalized bytes.

Animated images SHALL always be reduced to a single still (the first frame) and SHALL be reported to the model as animated with their frame count. Re-reading the same URL or sandbox path within one invocation SHALL NOT duplicate the image.

#### Scenario: Large-dimension image is normalized

- **WHEN** a valid image is wider or taller than the configured maximum dimension and otherwise within the byte limit
- **THEN** the media worker downscales it to fit the maximum dimension and the normalized image is passed to the model

#### Scenario: Within-limit image is passed through

- **WHEN** a valid, non-animated image is within the byte and dimension limits
- **THEN** its original bytes are passed to the model without a transcode or a media-worker round trip

#### Scenario: Animated image keeps one frame and says so

- **WHEN** the image is an animated GIF (or animated WebP/APNG), of any size
- **THEN** the model receives its first frame as a still image, and the text the model sees states that the image was animated and how many frames it has

#### Scenario: Byte limit exceeded

- **WHEN** an image exceeds the configured maximum byte size (and cannot be accepted)
- **THEN** the tool returns a descriptive error and adds no image

#### Scenario: Normalization unavailable

- **WHEN** an image needs normalization but the media worker does not answer
- **THEN** the tool returns a descriptive error and passes no unnormalized bytes to the model

#### Scenario: Duplicate read is deduplicated

- **WHEN** the model calls `ReadImageFromSandbox` twice with the same path in one invocation
- **THEN** the second call returns a confirmation without adding a second copy of the image

#### Scenario: Invocation image budget exceeded

- **WHEN** the model attempts to load more images than the configured maximum per invocation
- **THEN** the additional load is refused with a descriptive error and no image is added

### Requirement: Images Are Delivered as Model-Visible Content

Loaded images SHALL be delivered to the model as inline image content (`image_url`/data content, not text descriptions or sandbox-accessible URLs) in a user-role conversation message before the next model request. Once delivered, the image SHALL remain in the run's conversation for subsequent turns of the same invocation. Multiple images loaded before the next request SHALL be batched together.

#### Scenario: Loaded image survives another tool turn

- **WHEN** the model loads an image with `ReadImageFromSandbox`, receives it on the next turn, and then calls another tool
- **THEN** the image content is still present in the conversation sent on the following model request

#### Scenario: Multiple images are batched

- **WHEN** two valid images are loaded before the next model request
- **THEN** both appear as image parts in the same appended user message

### Requirement: Triggering Message Attachments Are Included

Images attached to the message that triggered an invocation (the prefix-command message or the target of the "Ask AI" message command) SHALL be loaded directly into the initial user prompt as image content, subject to the same validation and limits as tool-loaded images. A failure or over-limit attachment SHALL NOT abort the invocation; it SHALL be omitted and the reason noted in the prompt text seen by the model. An attachment-only message SHALL still produce a usable invocation.

#### Scenario: Prefix command with attached image

- **WHEN** a user posts an image with `!ai what is this` and the message contains a valid PNG attachment
- **THEN** the image is included as image content in the initial user prompt without the model calling a tool

#### Scenario: Ask AI on an attachment-only message

- **WHEN** a user invokes the "Ask AI" message command on a message that has only an image attachment and no text
- **THEN** the invocation still runs and the image is included in the initial user prompt

#### Scenario: Oversized triggering attachment

- **WHEN** the triggering message has an image attachment that is rejected by validation or size limits
- **THEN** the invocation proceeds without that image and the prompt text tells the model the attachment could not be loaded

#### Scenario: Triggering attachment is animated

- **WHEN** the triggering message contains an animated GIF
- **THEN** the invocation includes the first frame as image content and the prompt text tells the model the attachment was animated
