# Builds the program for Linux on an old system on purpose: a Linux program runs where the C library is as old as the one it was built with, or newer. AlmaLinux 8 has 2.28 (2018), so the program also runs on
# RHEL 8, Debian 10 and Ubuntu 20.04.
#   docker build -f tools/linux.Dockerfile --build-arg VERSION=1.2.3 --output out .
FROM mcr.microsoft.com/dotnet/sdk:11.0-aot AS sdk
FROM almalinux:8@sha256:768bedc30fe0a536adb0a65d2eddb7caad364e514fbddd0ae9e026975f590342 AS build
RUN dnf -y -q install clang lld zlib-devel libicu
COPY --from=sdk /usr/share/dotnet /usr/share/dotnet
ENV PATH=/usr/share/dotnet:$PATH DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src ./src
ARG TARGETARCH
ARG VERSION=0.0.0-dev
RUN case "${TARGETARCH:-amd64}" in arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;; esac \
 && dotnet publish src/TetherTrade.Connector.Agent -c Release -r "$rid" -p:Version="$VERSION" -p:ContinuousIntegrationBuild=true -o /out

FROM scratch
COPY --from=build /out/tt-connector /out/THIRD-PARTY-NOTICES.txt /
