# Spec Delta

## MODIFIED Requirements

### Requirement: Download into the Sandbox
The `DownloadMedia` tool SHALL use the existing downloader infrastructure, but yt-dlp SHALL run in the media worker rather than in the bot: absolute http(s) URLs SHALL go through `IMediaDownloader.DownloadMediaFromUrl` (which applies URL corrections and reports structured errors instead of throwing), and yt-dlp search queries (e.g. `ytsearch:...`, `scsearch:...`) SHALL go straight to `IDownloaderServiceFactory` because they are not URIs. It SHALL start the sandbox container if needed, fetch each downloaded file from the worker's job, and stream it into the sandbox over `PUT /file` at `/work/downloads/{filename}`. The bot SHALL NOT write the file to a host directory of its own choosing and SHALL NOT execute a downloader process.

#### Scenario: Successful download
- **WHEN** the LLM calls `DownloadMedia("https://example.com/video.mp4")`
- **THEN** the media worker downloads it with yt-dlp or Cobalt and the bot streams the bytes to `/work/downloads/video.mp4` in the sandbox

#### Scenario: Search query download
- **WHEN** the LLM calls `DownloadMedia("ytsearch:funny cats")`
- **THEN** the media worker resolves the query with yt-dlp and the result is streamed to `/work/downloads/`

#### Scenario: Audio-only download
- **WHEN** the LLM calls `DownloadMedia("https://example.com/video.mp4", audioOnly: true)`
- **THEN** the file is downloaded as audio-only by the worker and streamed to `/work/downloads/`

## ADDED Requirements

### Requirement: Downloads Are Delegated To The Worker

Every download path — slash/text commands, auto-download, and the AI `DownloadMedia` tool — SHALL
obtain yt-dlp results from the media worker and SHALL release the worker job after the bytes are
consumed. The bot SHALL NOT run yt-dlp itself; Cobalt remains a remote HTTP backend selected by
the existing priority rules.

#### Scenario: Command download uses the worker
- **WHEN** a user runs the download command on a supported URL
- **THEN** the bot requests the job from the media worker, streams the result, and releases the job

#### Scenario: Worker failure is reported
- **WHEN** the worker is unreachable or returns a structured download error
- **THEN** the command reports the error and no local yt-dlp process is started

#### Scenario: Instagram still prefers Cobalt
- **WHEN** an Instagram URL is downloaded
- **THEN** Cobalt is attempted first and the media worker is the fallback, as before
