FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /Dotto.Bot

# Copy just the project files and restore first. This layer is only invalidated
# when a .csproj changes, so the (slow) restore stays cached across builds.
COPY Dotto.Ai/Dotto.Ai.csproj                                     Dotto.Ai/
COPY Dotto.Domain/Dotto.Domain.csproj                             Dotto.Domain/
COPY Dotto.Application/Dotto.Application.csproj                     Dotto.Application/
COPY Dotto.Bot/Dotto.Bot.csproj                                     Dotto.Bot/
COPY Dotto.Common/Dotto.Common.csproj                               Dotto.Common/
COPY Dotto.Database/Dotto.Database.csproj                           Dotto.Database/
COPY Dotto.Discord/Dotto.Discord.csproj                             Dotto.Discord/
COPY Dotto.Downloader/Dotto.Downloader.csproj                       Dotto.Downloader/
COPY Dotto.Downloader.Contracts/Dotto.Downloader.Contracts.csproj   Dotto.Downloader.Contracts/
COPY Dotto.Ffmpeg/Dotto.Ffmpeg.csproj                               Dotto.Ffmpeg/
COPY Dotto.Ffmpeg.Contracts/Dotto.Ffmpeg.Contracts.csproj           Dotto.Ffmpeg.Contracts/
COPY Dotto.FileUpload/Dotto.FileUpload.csproj                       Dotto.FileUpload/

# Restore here, leaving the packages inside the image layer so they come back
# with it on a layer-cache hit. Only the bot's graph is restored (not the test
# project's packages), and EF Core tooling - and the Roslyn workspaces it pulls
# in, ~150 MB - is design-time only, so it is skipped for the image build.
RUN dotnet restore Dotto.Bot/Dotto.Bot.csproj -p:EfTools=false

# Copy everything else (only rebuilds when source actually changes).
COPY . ./

# Build and publish a release, skipping the restore we already did.
# Publish the Bot (exe) project: it pulls in every runtime dependency but leaves
# the test assemblies out of the final image.
RUN dotnet publish Dotto.Bot/Dotto.Bot.csproj -c Release -o out --no-restore -p:EfTools=false

FROM mwader/static-ffmpeg AS ffmpeg

# Build runtime image
FROM mcr.microsoft.com/dotnet/runtime:10.0
COPY --from=denoland/deno:bin-2.5.6 /deno /usr/local/bin/deno
COPY --from=ffmpeg /ffmpeg /usr/local/bin/ffmpeg
COPY --from=ffmpeg /ffprobe /usr/local/bin/ffprobe
WORKDIR /app

# Get yt-dlp (and other packages while we're at it)
# yt-dlp static build has a huge startup delay, so we're using the system python install.
#
# The sources are trimmed to main and backports dropped first: the full index is
# 34.6 MB (universe alone is 19.3 MB) and a CI runner pulls it at ~0.7 MB/s, so
# an untrimmed apt-get update costs ~33s on a cache miss. Everything installed
# here, and every dependency of it, lives in main. Translation indexes are
# skipped as well. If the base image ever stops using deb822 sources, this fails
# loudly rather than silently going back to the slow path.
RUN set -eux; \
	sed -i -E 's/^Components: .*/Components: main/; s/-backports//' /etc/apt/sources.list.d/ubuntu.sources; \
	apt-get update -o Acquire::Languages=none; \
	apt-get install -y --no-install-recommends python3 xz-utils wget curl; \
	rm -rf /var/lib/apt/lists/*; \
	curl -fsSL https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux -o /usr/local/bin/yt-dlp; \
	chmod a+rx /usr/local/bin/yt-dlp

COPY --from=build /Dotto.Bot/out .
ENTRYPOINT ["dotnet", "Dotto.Bot.dll"]