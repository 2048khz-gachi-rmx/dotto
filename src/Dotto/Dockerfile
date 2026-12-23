FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /Dotto.Bot

# Copy just the project files and restore first. This layer is only invalidated
# when a .csproj changes, so the (slow) restore stays cached across builds.
COPY src/Dotto/Dotto.Ai/Dotto.Ai.csproj                                     Dotto.Ai/
COPY src/Dotto/Dotto.Domain/Dotto.Domain.csproj                             Dotto.Domain/
COPY src/Dotto/Dotto.Application/Dotto.Application.csproj                     Dotto.Application/
COPY src/Dotto/Dotto.Bot/Dotto.Bot.csproj                                     Dotto.Bot/
COPY src/Dotto/Dotto.Common/Dotto.Common.csproj                               Dotto.Common/
COPY src/Dotto/Dotto.Database/Dotto.Database.csproj                           Dotto.Database/
COPY src/Dotto/Dotto.Discord/Dotto.Discord.csproj                             Dotto.Discord/
COPY src/Dotto/Dotto.Downloader/Dotto.Downloader.csproj                       Dotto.Downloader/
COPY src/Dotto/Dotto.Downloader.Contracts/Dotto.Downloader.Contracts.csproj   Dotto.Downloader.Contracts/
COPY src/Dotto/Dotto.Ffmpeg/Dotto.Ffmpeg.csproj                               Dotto.Ffmpeg/
COPY src/Dotto/Dotto.Ffmpeg.Contracts/Dotto.Ffmpeg.Contracts.csproj           Dotto.Ffmpeg.Contracts/
COPY src/Dotto/Dotto.FileUpload/Dotto.FileUpload.csproj                       Dotto.FileUpload/
COPY src/Dotto/Dotto.MediaWorker/Dotto.MediaWorker.csproj                     Dotto.MediaWorker/

# Restore here, leaving the packages inside the image layer so they come back
# with it on a layer-cache hit. Only the bot's graph is restored (not the test
# project's packages), and EF Core tooling - and the Roslyn workspaces it pulls
# in, ~150 MB - is design-time only, so it is skipped for the image build.
RUN dotnet restore Dotto.Bot/Dotto.Bot.csproj -p:EfTools=false

# Copy everything else (only rebuilds when source actually changes).
COPY src/Dotto/ ./

# Build and publish a release, skipping the restore we already did.
# Publish the Bot (exe) project: it pulls in every runtime dependency but leaves
# the test assemblies out of the final image.
RUN dotnet publish Dotto.Bot/Dotto.Bot.csproj -c Release -o out --no-restore -p:EfTools=false

# Runtime image. yt-dlp, ffmpeg and Deno deliberately live only in the
# media-worker image now: the bot process never executes them.
FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app

COPY --from=build /Dotto.Bot/out .
ENTRYPOINT ["dotnet", "Dotto.Bot.dll"]
