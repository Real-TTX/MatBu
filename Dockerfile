# syntax=docker/dockerfile:1

# ---------------------------------------------------------------------------
# Build stage
# ---------------------------------------------------------------------------
# The build runs on the builder's own platform: the published app is portable (no app host), so the arm64 image needs no emulation here.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
# The version (MatBu.csproj): CI sets release (main) or nightly (dev) with its run number; without arguments the build is local-<date>.
ARG Channel=local
ARG BuildNumber=0
ARG BuildDate=
WORKDIR /src

# Restore first (better layer caching).
COPY ["MatBu.csproj", "."]
COPY ["MatBu.Repository/MatBu.Repository.csproj", "MatBu.Repository/"]
RUN dotnet restore "MatBu.csproj"

COPY . .
# Fall back to today's date when BuildDate is not supplied, so the version never ends in "-".
RUN BUILD_DATE="${BuildDate:-$(date -u +%Y%m%d)}" && \
    dotnet publish "MatBu.csproj" -c Release -o /app/publish --no-restore \
    -p:UseAppHost=false \
    -p:Channel=$Channel -p:BuildNumber=$BuildNumber -p:BuildDate=$BUILD_DATE

# ---------------------------------------------------------------------------
# Runtime stage (ASP.NET Core base image)
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

LABEL org.opencontainers.image.title="MatBu" \
      org.opencontainers.image.description="Backup & Sync für Dateien, SMB-Freigaben, Docker-Volumes und Proxmox – mit Secondary-Instanzen hinter der Firewall" \
      org.opencontainers.image.source="https://github.com/Real-TTX/MatBu"

# curl for the health check, smbclient for SMB sources and targets, samba for the Macs that back up with Time Machine and avahi to make that known in the network
# (both run only when there is an access for a Mac).
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl smbclient samba samba-vfs-modules avahi-daemon \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:9293 \
    MATBU_DATA_PATH=/data
# SQLite and the compression take their memory from the C library. It would keep a store for every thread and give little of it back.
ENV MALLOC_ARENA_MAX=2 \
    MALLOC_TRIM_THRESHOLD_=131072 \
    MALLOC_MMAP_THRESHOLD_=131072
# 8007: the receiver for Proxmox VE, 445: the server for Time Machine; each is open only while there is an access for it.
EXPOSE 9293 8007 445

# Everything MatBu keeps lives in /data: the database, the keys, the settings, the transfer cache.
VOLUME ["/data"]

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD curl -fsS http://127.0.0.1:9293/api/health || exit 1
ENTRYPOINT ["dotnet", "MatBu.dll"]
