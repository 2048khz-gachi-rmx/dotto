# Spec Delta

## Purpose

Defines the bot-visible video compression behavior — method selection, size thresholds, streamed
results and failure handling — now that encoding is a media-worker job instead of a local process.

## ADDED Requirements

### Requirement: Compression Runs In The Worker

The bot SHALL send the input video stream and the selected compression method to the media
worker and SHALL receive the encoded stream from it. The bot SHALL NOT run ffmpeg itself and
SHALL NOT buffer the entire input or output in memory. Input whose length is unknown (a
non-seekable source) MAY be spooled to a bot-owned temp file to learn its length; the bot SHALL
remove it after the request. The bot SHALL write no ffmpeg input, output or pass-log files.

#### Scenario: Attachment is encoded by the worker
- **WHEN** a user posts a video in a channel with the recompress flag
- **THEN** the bot uploads the attachment to the worker and attaches the returned stream

#### Scenario: Bot holds no temp encode files
- **WHEN** a compression job completes or fails
- **THEN** the bot has written no ffmpeg input, output or pass-log files

### Requirement: Supported Methods

Compression SHALL support the configured methods: VP9 producing WebM, and AV1 producing MP4.
The channel or command default SHALL select the method. An unsupported method SHALL fail with an
explicit error rather than silently choosing another encoder.

#### Scenario: VP9 produces WebM
- **WHEN** compression is requested with the VP9 method
- **THEN** the result is a `.webm` stream

#### Scenario: AV1 produces MP4
- **WHEN** compression is requested with the AV1 method
- **THEN** the result is a `.mp4` stream

#### Scenario: Unknown method rejected
- **WHEN** compression is requested with a method the worker does not support
- **THEN** the operation fails with an explicit unsupported-method error

### Requirement: Streamed Result Metadata

A successful compression SHALL report the original size, compressed size and output extension
alongside the output stream. The bot SHALL be able to attach the stream without seeking it, and
SHALL read its length from the response rather than re-buffering it.

#### Scenario: Sizes reported
- **WHEN** a 40 MB video is compressed to 12 MB
- **THEN** the result reports 40 MB original, 12 MB compressed, and the stream is attached as-is

#### Scenario: Non-seekable output accepted
- **WHEN** the worker returns a forward-only stream
- **THEN** attaching it does not require seeking or re-reading

### Requirement: Threshold Behavior

Compression results SHALL still be discarded when the configured thresholds say compression is
not worthwhile: a compressed/original ratio above the never-compress ratio, or savings below the
minimum saving size while above the always-compress ratio. Discarding SHALL release the worker
result stream.

#### Scenario: Ineffective compression discarded
- **WHEN** the ratio is above the never-compress threshold
- **THEN** the bot posts no compressed attachment and releases the result

#### Scenario: Worthwhile compression kept
- **WHEN** the ratio is below the always-compress threshold
- **THEN** the bot posts the compressed attachment

### Requirement: Failure Semantics

A failed encode SHALL produce a failure result containing a diagnostic message and no output
stream. The bot SHALL NOT attach a partial or empty stream, and SHALL surface the failure without
crashing the event handler.

#### Scenario: Undecodable input
- **WHEN** the worker cannot decode the uploaded video
- **THEN** the compression returns a failure result and no attachment is posted

#### Scenario: Worker unreachable
- **WHEN** the worker cannot be reached
- **THEN** compression returns an explicit worker-unavailable failure and the bot does not spawn ffmpeg locally

### Requirement: Concurrent Compressions Are Bounded

The number of compression jobs the bot submits concurrently SHALL be bounded, and excess work
SHALL wait for a free worker slot for a bounded period rather than starting unbounded worker
jobs; a still-saturated worker SHALL fail the request with an explicit busy error, which the
bot SHALL surface to the user.

#### Scenario: Burst of videos
- **WHEN** several videos require compression at once
- **THEN** no more than the configured number of worker compression jobs run concurrently, and
  excess requests either wait for a slot or fail with an explicit busy error
