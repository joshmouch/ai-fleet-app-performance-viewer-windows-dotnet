# syntax=docker/dockerfile:1
# Packs the performance viewer as the host package @joshmouch/ai-fleet-app-performance-viewer-windows-dotnet (recipes.json outcome
# host-package-windows-x64, stage package): the win-x64 single-file executable, framework-dependent as the project declares, cross-built
# on Linux (EnableWindowsTargeting brings the Windows desktop reference packs). Its checks run on Windows (.github/workflows).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ENV DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 NUGET_PACKAGES=/cache/nuget/packages NUGET_CERT_REVOCATION_MODE=offline
WORKDIR /src
# nuget.org is the cluster's BaGetter, which mirrors it: build containers have no public egress.
ARG NUGET_SOURCE=http://bagetter.nuget.svc.cluster.local:8080/v3/index.json
RUN dotnet nuget update source nuget.org --source "$NUGET_SOURCE" --allow-insecure-connections
# The packages download from the declarations alone, before any source.
COPY --link PerformanceViewer.csproj ./
COPY --link Core/PerformanceViewer.Core.csproj Core/
RUN --mount=type=cache,target=/cache/nuget/packages,sharing=shared dotnet restore PerformanceViewer.csproj -p:EnableWindowsTargeting=true
COPY --link . .
# The guest samplers the executable embeds are their own repositories, this outcome's `with` inputs (recipes.json).
COPY --link --from=with-ai-fleet-guest-sampler-python GuestDiskIo.py /samplers/python/
COPY --link --from=with-ai-fleet-guest-sampler-shell GuestCpu.sh GuestCommands.sh /samplers/shell/
RUN --mount=type=cache,target=/cache/nuget/packages,sharing=shared dotnet publish PerformanceViewer.csproj -c Release --no-restore -p:EnableWindowsTargeting=true \
      -p:GuestSamplerPythonRoot=/samplers/python -p:GuestSamplerShellRoot=/samplers/shell -o /out \
 && mkdir /pkg && cp "/out/AI Fleet Cluster Performance Viewer.exe" /pkg/ai-fleet-app-performance-viewer-windows-dotnet.exe \
 && printf '{"name":"@joshmouch/ai-fleet-app-performance-viewer-windows-dotnet","version":"%s","description":"The AI Fleet performance viewer, a Windows desktop app","license":"MIT","os":["win32"],"files":["*.exe","LICENSE"]}\n' \
      "$(dotnet msbuild PerformanceViewer.csproj -nologo -getProperty:Version)" > /pkg/package.json \
 && cp LICENSE /pkg/

FROM node:24-bookworm-slim@sha256:a5f4366e834695d5f363b920c104953a535d3a9864d1bdf74566a0ebe01daee5 AS pack
COPY --from=build /pkg/ /pkg/
RUN mkdir /out && npm pack /pkg --ignore-scripts --pack-destination /out

# The package the release publishes: the packed files alone at its root.
FROM scratch AS package
COPY --from=pack /out/ /
