ARG ALLSTARR_VERSION=development

# The dashboard and the application are built once, on the machine that runs the build. Their output is the same
# for every architecture (static files and portable .NET assemblies), so only the runtime stage is built per
# platform. Compiling them again under emulation for ARM took 45 minutes and sometimes never finished.

# Replacement WebUI build stage
FROM --platform=$BUILDPLATFORM node:22.23.1-alpine3.23@sha256:8516dce0483394d5708d4b2ee6cacb79fb1d617ea4e2787c2120bcca92ce372e AS webui
WORKDIR /src/webui

COPY webui/package.json webui/package-lock.json ./
RUN npm ci

COPY webui/ ./
COPY allstarr/AppVersion.cs /src/allstarr/AppVersion.cs
RUN npm run build

# Build stage
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.301@sha256:ea8bde36c11b6e7eec2656d0e59101d4462f6bd630730f2c8201ed0572b295d5 AS build
WORKDIR /src

COPY allstarr.sln .
COPY Directory.Build.props .
COPY allstarr/allstarr.csproj allstarr/
COPY allstarr/AppVersion.cs allstarr/

RUN dotnet restore allstarr/allstarr.csproj

COPY allstarr/ allstarr/

# The container starts with "dotnet allstarr.dll", so the native launcher, the one file tied to the build machine's
# architecture, is left out.
RUN dotnet publish allstarr/allstarr.csproj -c Release --no-restore -o /app/publish -p:UseAppHost=false
COPY .env.example /app/publish/

# The packages bring their native libraries for every system .NET runs on, close to half a gigabyte. The image keeps
# the ones for its own processor.
FROM --platform=$BUILDPLATFORM build AS published
ARG TARGETARCH
RUN case "$TARGETARCH" in amd64) keep=linux-x64 ;; arm64) keep=linux-arm64 ;; *) exit 0 ;; esac \
    && test -d "/app/publish/runtimes/$keep" \
    && find /app/publish/runtimes -mindepth 1 -maxdepth 1 ! -name "$keep" -exec rm -rf {} +

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0.9@sha256:7644f992230d35cf230017189d4038c0ae0f7388b13f4f7ae1900a155bafb597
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

COPY --from=published /app/publish .
COPY --from=webui /src/webui/build ./wwwroot/

# Program.cs owns both listeners. Clear the base image's default HTTP_PORTS value
# so Kestrel does not report a duplicate address override during every startup.
ENV ASPNETCORE_HTTP_PORTS=

EXPOSE 8080 5275

# Last, so a new commit only changes this small layer.
ARG ALLSTARR_REVISION=
ENV ALLSTARR_REVISION=${ALLSTARR_REVISION}

ENTRYPOINT ["dotnet", "allstarr.dll"]
