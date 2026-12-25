# Shared Python + non-free FFmpeg (ffmpeg/ffprobe) runtime from src/base-image.
FROM base
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 HOME=/tmp
# Basics an assistant reaches for: file inspection, process/connection view, archives, DNS and
# connectivity probes, and a pager. Deliberately no compilers or heavy media suites.
RUN apt-get update && apt-get install -y --no-install-recommends \
        curl jq ca-certificates \
        file less tree bc procps lsof time bsdmainutils xxd \
        zip unzip xz-utils bzip2 zstd \
        bind9-dnsutils iputils-ping netcat-openbsd iproute2 whois wget \
        ncal git fonts-dejavu-core ripgrep \
    && rm -rf /var/lib/apt/lists/*

# Charting an assistant can actually use: matplotlib needs numpy and pill, and ships DejaVu
# itself; Pillow can use the DejaVu files installed above for text. Versions pinned so the
# image does not drift between builds.
RUN pip install --no-cache-dir \
        "matplotlib==3.11.2" "numpy==2.5.4" "pillow==13.0.0" \
    && find / -name '__pycache__' -prune -exec rm -rf {} + 2>/dev/null || true
ENV MPLCONFIGDIR=/tmp/matplotlib

COPY dotto-exec /usr/local/bin/dotto-exec
RUN chmod a+rx /usr/local/bin/dotto-exec
RUN addgroup --system dotto && adduser --system --ingroup dotto dotto
USER dotto
WORKDIR /work
# sandboxd drives this container with docker exec; PID 1 just stays alive.
CMD ["sleep", "infinity"]
