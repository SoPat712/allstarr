ARG ALLSTARR_VERSION=development

# The dashboard and the application are built on the machine that runs the build, for whichever processor the image is
# for. Only the runtime stage runs on that processor: compiling under emulation for ARM took 45 minutes and sometimes
# never finished.

# Replacement WebUI build stage
FROM --platform=$BUILDPLATFORM node:22.23.1-alpine3.23@sha256:8516dce0483394d5708d4b2ee6cacb79fb1d617ea4e2787c2120bcca92ce372e AS webui
WORKDIR /src/webui

COPY webui/package.json webui/package-lock.json ./
RUN npm ci

COPY webui/ ./
COPY allstarr/AppVersion.cs /src/allstarr/AppVersion.cs
RUN npm run build

# Build stage
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

COPY allstarr.sln .
COPY Directory.Build.props .
COPY allstarr/allstarr.csproj allstarr/
COPY allstarr/AppVersion.cs allstarr/

# Publishing for one system leaves out the packages' native libraries for all the others, close to half a gigabyte.
# ReadyToRun compiles the code ahead of time for 30 MB more to download: on one processor core Allstarr answers after 5
# to 6 seconds instead of 9. The container starts with "dotnet allstarr.dll", so there is no native launcher.
ARG TARGETARCH
RUN case "$TARGETARCH" in \
        amd64|"") echo linux-x64 ;; \
        arm64) echo linux-arm64 ;; \
        *) echo "Allstarr runs on amd64 and arm64, not $TARGETARCH." >&2; exit 1 ;; \
    esac > /runtime && dotnet restore allstarr/allstarr.csproj -r "$(cat /runtime)" -p:PublishReadyToRun=true

COPY allstarr/ allstarr/

RUN dotnet publish allstarr/allstarr.csproj -c Release --no-restore -o /app/publish -p:UseAppHost=false \
    -r "$(cat /runtime)" --self-contained false -p:PublishReadyToRun=true
COPY .env.example /app/publish/

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
ARG ALLSTARR_VERSION
LABEL org.opencontainers.image.version="${ALLSTARR_VERSION}"
WORKDIR /app

# ffmpeg's package asks for a graphics driver and its compiler, 180 MB that only video output to a screen would load.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl ffmpeg \
    && dpkg --purge --force-depends $(dpkg-query -W -f='${Package}\n' 'libllvm*' mesa-libgallium) \
    && ffmpeg -hide_banner -loglevel error -f lavfi -i sine=duration=1 -c:a flac -f null - \
    && rm -rf /var/lib/apt/lists/*

RUN install -d /app/data /app/data/downloads /app/data/kept /app/data/cache /app/data/extensions /app/data/backups

COPY --from=build /app/publish .
COPY --from=webui /src/webui/build ./wwwroot/

# Program.cs owns both listeners. Clear the base image's default HTTP_PORTS value
# so Kestrel does not report a duplicate address override during every startup.
ENV ASPNETCORE_HTTP_PORTS=

# The system allocator otherwise keeps up to eight memory pools per processor core, each holding on to what was freed in it.
ENV MALLOC_ARENA_MAX=4

EXPOSE 8080 5275

# Last, so a new commit only changes this small layer.
ARG ALLSTARR_REVISION=
ENV ALLSTARR_REVISION=${ALLSTARR_REVISION}

ENTRYPOINT ["dotnet", "allstarr.dll"]
