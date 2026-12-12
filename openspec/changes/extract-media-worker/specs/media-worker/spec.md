# Spec Delta

## Purpose

Defines the out-of-process media service that performs every yt-dlp extraction and ffmpeg encode
for the bot, exposes them as streaming HTTP jobs, and runs under the same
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

### Requirement: Private Network Only

The worker SHALL listen only on the dedicated `media` bridge, SHALL publish no host ports, and
SHALL have no application-level authentication because no other container is attached to that
bridge. The bot SHALL be the only client.

#### Scenario: No host exposure
- **WHEN** a process outside the `media` bridge tries to reach the worker
- **THEN** there is no published port and the connection fails

#### Scenario: Worker unavailable
- **WHEN** the bot cannot reach the worker on the bridge
- **THEN** the operation fails closed instead of falling back to local process execution

### Requirement: Metadata Probe

`POST /probe` SHALL accept the query and a maximum entry count, run yt-dlp in simulate/dump-json
mode, and return each entry's index and raw extraction metadata without downloading media. The
returned entry count SHALL NOT exceed the requested maximum even if yt-dlp prints more entries.
The probe SHALL write no job or work files; it MAY refresh the operator-provided cookie jar
mounted read-write for that purpose. The probe SHALL NOT persist state between requests.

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

### Requirement: Concurrent File Streaming

The worker SHALL serve all of a job's file streams concurrently over an async HTTP server with
per-response backpressure, and SHALL NOT pin one thread per open stream. Opening every file of
a job at once SHALL NOT starve other requests. Concurrent requests SHALL be capped explicitly;
a request past the cap SHALL be rejected with a busy error.

#### Scenario: Whole playlist opened at once
- **WHEN** the bot opens every file stream of a 20-entry job before reading any of them
- **THEN** all streams are served concurrently and `/ping` still answers

#### Scenario: Request cap exceeded
- **WHEN** more concurrent HTTP requests arrive than the configured cap
- **THEN** the excess request is rejected with a busy error

### Requirement: Health Check And Stream Idle Timeout

The health-check endpoint SHALL remain available at the request-admission cap. Streaming
response writes SHALL have an idle timeout so a client that stops reading cannot retain request
resources indefinitely.

#### Scenario: Busy worker stays healthy
- **WHEN** the worker is at its request-admission cap
- **THEN** `/ping` still answers so the worker is not restarted

#### Scenario: Client stops reading
- **WHEN** a client stops reading a streaming response past the idle timeout
- **THEN** the response closes and its request resources are released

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
It SHALL reject other schemes and any submitted URL whose resolved addresses are loopback,
private, link-local, CGNAT or cloud-metadata addresses before yt-dlp is started. Redirect targets
SHALL be constrained by the L3 egress policy; the worker does not preflight redirect chains in
user space.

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
(`/work`) and `/tmp`, and no Docker or Podman socket. Its environment SHALL contain only
worker configuration, never the Discord token, database credentials, S3 keys or LLM keys.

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

The worker SHALL cap concurrently running jobs and HTTP requests, SHALL enforce a per-request
timeout, SHALL kill the whole process group of a timed-out or cancelled job, and SHALL bound
scratch usage through the `/work` tmpfs size. A job that exceeds a bound SHALL fail with an explicit error and SHALL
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
