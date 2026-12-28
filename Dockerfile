# Stage 1: Build & publish .NET 10 Web service
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/KookRecorder.Core/KookRecorder.Core.csproj src/KookRecorder.Core/
COPY src/KookRecorder.Web/KookRecorder.Web.csproj src/KookRecorder.Web/
RUN dotnet restore src/KookRecorder.Web/KookRecorder.Web.csproj

COPY src/KookRecorder.Core/ src/KookRecorder.Core/
COPY src/KookRecorder.Web/ src/KookRecorder.Web/
RUN dotnet publish src/KookRecorder.Web/KookRecorder.Web.csproj \
    -c Release \
    --no-restore \
    -o /app/publish

# Stage 2: Minimal runtime with FFmpeg for lossless FLAC/Opus/M4A export
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg curl tzdata ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /appdata /recordings

COPY --from=build /app/publish ./

ENV TZ=Asia/Shanghai \
    PORT=8080 \
    APP_DATA_DIR=/appdata \
    RECORDINGS_DIR=/recordings \
    EXPORT_FORMAT=Flac \
    EXPORT_MONO=false

EXPOSE 8080
VOLUME ["/appdata", "/recordings"]

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD curl -fsS "http://127.0.0.1:${PORT}/api/health" || exit 1

ENTRYPOINT ["dotnet", "KookRecorder.Web.dll"]
