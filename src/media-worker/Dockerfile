# Shared Python + non-free FFmpeg (ffmpeg/ffprobe) runtime from src/base-image.
FROM base

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    YTDLP_VERSION=2026.12.06 \
    YTDLP_SHA256=72dc239eb5d7706361f166198753981d5353ef2d44672d0a5034a57ce595b26d

# yt-dlp's YouTube extraction needs a JS runtime (Deno).
COPY --from=denoland/deno:bin-2.5.6@sha256:2f5f9d651af33c337767c423a340f76df35e35ff8ff4734210237b9c6fed94c7 /deno /usr/local/bin/deno

RUN set -eux; \
    curl -fsSL --retry 3 \
        "https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp" \
        -o /usr/local/bin/yt-dlp; \
    echo "${YTDLP_SHA256}  /usr/local/bin/yt-dlp" | sha256sum -c -; \
    chmod a+rx /usr/local/bin/yt-dlp /usr/local/bin/deno

# Starlette + uvicorn: pinned wheels with hashes, installed as root into the
# system site-packages. The readonly rootfs at runtime cannot be written to.
COPY requirements.txt /requirements.txt
RUN pip install --no-cache-dir --require-hashes -r /requirements.txt

COPY server.py /server.py
COPY worker.py /worker.py
COPY healthcheck.py /healthcheck.py

# The runtime user is non-root and the root filesystem is read-only; /work and
# /tmp are tmpfs mounts provided by the deployment compose.
RUN addgroup --system dotto && adduser --system --ingroup dotto dotto
USER dotto
WORKDIR /work
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["python3", "/healthcheck.py"]

CMD ["python3", "/server.py"]
