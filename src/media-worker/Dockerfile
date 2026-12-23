FROM python:3.13-slim@sha256:168d3a5d10f2152f8e8d77b6843ac82c22a846cfefeef7afdf9aa630404e82a7

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    YTDLP_VERSION=2026.12.06 \
    YTDLP_SHA256=72dc239eb5d7706361f166198753981d5353ef2d44672d0a5034a57ce595b26d

# ffmpeg/ffprobe come from a pinned static build so the runtime image needs no
# media libraries. yt-dlp's YouTube extraction needs a JS runtime (Deno).
COPY --from=denoland/deno:bin-2.5.6@sha256:2f5f9d651af33c337767c423a340f76df35e35ff8ff4734210237b9c6fed94c7 /deno /usr/local/bin/deno
COPY --from=mwader/static-ffmpeg@sha256:0995eb8774ca637592847cbe1d0f04db1902ef9d758aadf0c3fd4b503decea7a /ffmpeg /usr/local/bin/ffmpeg
COPY --from=mwader/static-ffmpeg@sha256:0995eb8774ca637592847cbe1d0f04db1902ef9d758aadf0c3fd4b503decea7a /ffprobe /usr/local/bin/ffprobe

RUN set -eux; \
    apt-get update -o Acquire::Languages=none; \
    apt-get install -y --no-install-recommends ca-certificates curl xz-utils; \
    rm -rf /var/lib/apt/lists/*; \
    curl -fsSL --retry 3 \
        "https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp" \
        -o /usr/local/bin/yt-dlp; \
    echo "${YTDLP_SHA256}  /usr/local/bin/yt-dlp" | sha256sum -c -; \
    chmod a+rx /usr/local/bin/yt-dlp /usr/local/bin/ffmpeg /usr/local/bin/ffprobe /usr/local/bin/deno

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
