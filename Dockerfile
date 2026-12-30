# The self-hosted connector agent as a container: one Native AOT binary on the chiseled runtime-deps base (no shell, no package manager, non-root).
# Released images are ghcr.io/tethertrade/tt-connector (docs/install/docker.md). To build your own from this source:
#   docker build -t tt-connector .
# The state (identity key, pairing) is the /data volume: keep it, or the agent has to be paired again. What the agent may reach is connector.json, and only that.
FROM mcr.microsoft.com/dotnet/sdk:11.0-aot AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src ./src
ARG TARGETARCH
ARG VERSION=0.0.0-dev
RUN case "${TARGETARCH:-amd64}" in arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;; esac \
 && dotnet publish src/TetherTrade.Connector.Agent -c Release -r "$rid" -p:Version="$VERSION" -p:ContinuousIntegrationBuild=true -o /out \
 && mkdir -p /state

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled AS agent
ARG VERSION=0.0.0-dev
LABEL org.opencontainers.image.title="Tethertrade Connector" \
      org.opencontainers.image.description="Runs inside your own network and dials out, so Tethertrade can reach the systems you allow and nothing else." \
      org.opencontainers.image.source="https://github.com/Tethertrade/TetherTrade.Connector" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="$VERSION"
COPY --from=build /out/tt-connector /out/THIRD-PARTY-NOTICES.txt /app/
COPY LICENSE /app/
COPY --from=build --chown=1654:1654 /state /data
ENV TT_CONNECTOR_STATE=/data
VOLUME ["/data"]
USER 1654
ENTRYPOINT ["/app/tt-connector"]

# The same for the app of Home Assistant (home-assistant/): docker build --target home-assistant. Home Assistant gives the options and /data to root only, so it starts as root; the agent reads the options and
# is user 1654 from then on (HomeAssistant.cs).
FROM agent AS home-assistant
ARG VERSION=0.0.0-dev
LABEL io.hass.type="app" io.hass.version="$VERSION"
ENV TT_CONNECTOR_HOME_ASSISTANT=1 TT_CONNECTOR_STATE=/data/connector TT_CONNECTOR_RELAY=https://connect.tethertrade.io
USER 0

# Without --target: the image for everywhere else.
FROM agent
