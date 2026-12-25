# Non-free FFmpeg shared build from 2048khz-gachi-rmx/ffmpeg-autobuild
# (commit 2e805fa, 2026-12-24), pinned by multi-arch image digest. Its binaries
# use RUNPATH=$ORIGIN/../lib, so bin/ and lib/ must stay siblings under
# /opt/ffmpeg.
FROM ghcr.io/2048khz-gachi-rmx/ffmpeg-autobuild:nonfree-shared@sha256:d384b69f077064ed79b0034cec134aac132229d62a39912f56da1117546d42fa AS ffmpeg

# Shared runtime base for media-worker and the AI sandbox.
#
# Both images consume this image through the named build context `base`
# (docker-bake.hcl: `contexts = { base = "target:base" }`, dev compose:
# `additional_contexts: base: service:base-image`). They inherit the same
# Python and FFmpeg layers, so FFmpeg is stored once on disk instead of
# duplicated per image.
FROM python:3.13-slim@sha256:168d3a5d10f2152f8e8d77b6843ac82c22a846cfefeef7afdf9aa630404e82a7

# libxcb1 is linked by libavdevice/libavfilter; libstdc++6 is needed by the
# codec libraries linked into libavcodec.so. curl downloads yt-dlp at build
# time in the worker image and is part of the sandbox userland; ca-certificates
# is already in the Python base image (yt-dlp uses it for HTTPS verification).
RUN apt-get update -o Acquire::Languages=none; \
    apt-get install -y --no-install-recommends \
        curl libstdc++6 libxcb1; \
    rm -rf /var/lib/apt/lists/*

# Only ffmpeg and ffprobe are shipped; ffplay is not needed.
COPY --from=ffmpeg /opt/ffmpeg/bin/ffmpeg /opt/ffmpeg/bin/ffprobe /opt/ffmpeg/bin/
COPY --from=ffmpeg /opt/ffmpeg/lib /opt/ffmpeg/lib
COPY --from=ffmpeg /opt/ffmpeg/LICENSE /opt/ffmpeg/LICENSE

ENV PATH="/opt/ffmpeg/bin:${PATH}"
ENV HOME=/tmp
