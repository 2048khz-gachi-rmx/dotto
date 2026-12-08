# Spec Delta

## Purpose

Defines the out-of-process media service that performs every yt-dlp extraction and ffmpeg encode
for the bot, exposes them as authenticated streaming HTTP jobs, and runs under the same
internet-only containment as the AI sandbox.

## ADDED Requirements

### Requirement: Process Execution Boundary

The bot SHALL NOT execute `yt-dlp`, `ffmpeg`, `ffprobe` or any other media parser as a child
process. Every extraction, download and encode SHALL be performed by the `media-worker` container,
and the bot SHALL interact with it only through the defined HTTP API.

#### Scenario: Bot process tree contains no media tools
- **WHEN** the bot is downloading a video or compressing an attachment
- **THEN** the bot process tree contains no `yt-dlp` or `ffmpeg` process, and the corresponding process runs in the media worker container

#### Scenario: Worker unavailable fails closed
- **WHEN** the worker cannot be reached
- **THEN** the operation reports an explicit worker-unavailable error and the bot does not fall back to running a local media process

### Requirement: Authenticated API

Every worker request SHALL carry a shared secret in a dedicated header. A missing or incorrect
secret SHALL be rejected with HTTP 401 before any job is created. A worker configured without a
secret SHALL reject every request with HTTP 503. Secrets SHALL be compared in constant time and
SHALL NOT be logged.

#### Scenario: Unauthenticated request rejected
- **WHEN** a request omits the secret or supplies the wrong value
- **THEN** the worker responds 401 and starts no job

#### Scenario: Unconfigured worker fails closed
- **WHEN** the worker starts without a configured secret
- **THEN** every request receives 503 and no job runs

### Requirement: Metadata Probe

`POST /probe` SHALL accept the query and a maximum entry count, run yt-dlp in simulate/dump-json
mode, and return each entry's index and raw extraction metadata without downloading media. The
probe SHALL write no files and SHALL NOT persist state between requests.

#### Scenario: Playlist probe returns raw entries
- **WHEN** the bot probes a playlist query with a maximum of three entries
- **THEN** the response contains three entries, each with its index and the raw yt-dlp metadata

#### Scenario: Search query accepted
- **WHEN** the bot probes `ytsearch:funny cats`
- **THEN** the worker resolves it with yt-dlp and returns normal probe entries

### Requirement: Download Job Submission

`POST /download` SHALL accept the query plus the selected entries, each carrying its metadata and
chosen format, and SHALL download only those formats. It SHALL return a job identifier and, for
every produced file, its index, size, extension, title and format metadata. The worker SHALL
create job directories with random identifiers and SHALL NOT accept a client-supplied path.

#### Scenario: Selected formats are downloaded
- **WHEN** the bot submits one entry with a chosen video+audio format
- **THEN** the worker downloads that selection and returns a job with one file and its size

#### Scenario: Format selection stays in the bot
- **WHEN** the bot chooses different formats for two entries in one playlist
- **THEN** the worker downloads exactly those two selections without applying its own policy

### Requirement: Download File Streaming

`GET /jobs/{jobId}/files/{index}` SHALL stream the file with an explicit `Content-Length` and
without buffering the whole file in memory. A missing job or index SHALL return 404. Files SHALL
be readable only while the job is retained.

#### Scenario: File streams with a length
- **WHEN** the bot requests an existing file from a job
- **THEN** the response carries the file's bytes and a `Content-Length` matching its size

#### Scenario: Expired job is gone
- **WHEN** the bot requests a file after the job's retention window elapsed
- **THEN** the worker responds 404

### Requirement: Compression Streaming

`PUT /compress` SHALL accept the raw input bytes with an explicit `Content-Length`, plus the
method and its tuning parameters as query parameters. It SHALL respond with the encoded bytes,
`Content-Length`, and headers carrying the original size, compressed size and output extension.
A failed encode SHALL return an error status and a diagnostic message rather than a partial
output. The input SHALL be spooled to the worker's scratch space and removed with the request.

#### Scenario: Successful encode
- **WHEN** the bot uploads a video and requests the VP9 method
- **THEN** the response is a WebM stream with original-size, compressed-size and extension headers

#### Scenario: Failed encode is reported
- **WHEN** ffmpeg cannot decode the uploaded bytes
- **THEN** the worker responds with an error status and a diagnostic message and leaves no partial job files

### Requirement: URL Fetch Policy

The worker SHALL accept only absolute `http` or `https` URLs and yt-dlp search-query forms.
It SHALL reject other schemes and any URL whose resolved addresses are loopback, private,
link-local, CGNAT or cloud-metadata addresses, including after redirects. Rejection SHALL occur
before yt-dlp is started.

#### Scenario: Internal host rejected
- **WHEN** a download is submitted for `http://postgres:5999/` or `http://169.254.169.254/`
- **THEN** the worker rejects it without starting yt-dlp

#### Scenario: Public URL accepted
- **WHEN** a download is submitted for a public media URL
- **THEN** the URL passes the policy and extraction proceeds

#### Scenario: Unsupported scheme rejected
- **WHEN** a download is submitted for `file:///etc/passwd`
- **THEN** the worker rejects it without starting yt-dlp

### Requirement: Container Hardening

The worker container SHALL run with a read-only root filesystem, all Linux capabilities dropped,
`no-new-privileges`, a non-root user, a process-count limit, tmpfs mounts for scratch
(`/work`) and `/tmp`, and no Docker or Podman socket. Its environment SHALL contain only the
worker secret and worker configuration, never the Discord token, database credentials, S3 keys
or LLM keys.

#### Scenario: No Docker socket
- **WHEN** a process inside the worker tries to reach a Docker API socket
- **THEN** no socket exists and the attempt fails

#### Scenario: Scratch writes outside /work fail
- **WHEN** a job writes outside `/work` or `/tmp`
- **THEN** the write fails because the root filesystem is read-only

### Requirement: Egress Containment

The worker SHALL be able to reach public internet destinations and SHALL NOT reach the bot's
service network, the Docker API proxy, the host, the LAN, link-local/metadata addresses or CGNAT
ranges. The worker SHALL NOT be attached to the network carrying PostgreSQL or the socket proxy.

#### Scenario: Backend service unreachable
- **WHEN** a job tries to connect to `postgres`, `socket-protector` or a LAN address
- **THEN** the connection is dropped by the host egress filter

#### Scenario: Public host reachable
- **WHEN** a job connects to a public media host
- **THEN** the connection succeeds

### Requirement: Resource And Concurrency Bounds

The worker SHALL cap concurrently running jobs, SHALL enforce a per-request timeout, SHALL kill
the whole process group of a timed-out or cancelled job, and SHALL bound scratch usage through
the `/work` tmpfs size. A job that exceeds a bound SHALL fail with an explicit error and SHALL
leave no running child processes.

#### Scenario: Timed-out job leaves no children
- **WHEN** a download exceeds its timeout
- **THEN** the process group is killed and the request returns a timeout error

#### Scenario: Concurrency cap holds
- **WHEN** more requests arrive than the configured concurrency limit
- **THEN** excess requests wait or are rejected and no additional worker processes start

### Requirement: Job Lifetime And Cleanup

The worker SHALL delete a job's files when the bot releases it, and SHALL delete unreleased jobs
after a retention window. Cleanup SHALL be based on worker-generated job identifiers only, and
SHALL NOT follow or accept client-supplied paths.

#### Scenario: Released job cleaned up
- **WHEN** the bot deletes a completed download job
- **THEN** the job directory and its files no longer exist

#### Scenario: Abandoned job expires
- **WHEN** the bot never releases a job and the retention window elapses
- **THEN** the worker removes the job on its own

### Requirement: No Worker-Authored Paths On The Bot

The bot SHALL treat job identifiers and metadata as opaque values. It SHALL NOT resolve a
worker-supplied path in its own filesystem namespace and SHALL NOT open a file by a path received
from the worker; file bytes SHALL cross the boundary only through the streaming endpoint.

#### Scenario: Filename is not used as a path
- **WHEN** a downloaded title contains `../../app/appsettings.json`
- **THEN** the bot uses it only as display text and reads no local file at that path
