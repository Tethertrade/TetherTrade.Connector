# The self-hosted connector agent as a container: one Native AOT binary on the chiseled runtime-deps base (no shell, no package manager, non-root).
#   docker build -t tt-connector .
#   docker run -d --name tt-connector --restart unless-stopped -v tt-connector:/data -v ./connector.json:/data/connector.json:ro \
#       -e TT_CONNECTOR_RELAY=https://connect.example.com -e TT_CONNECTOR_PAIRING_CODE=<code from the Portal> tt-connector
# The state (identity key, pairing) is the /data volume: keep it, or the agent has to be paired again. What the agent may reach is connector.json, and only that.
FROM mcr.microsoft.com/dotnet/sdk:11.0-aot AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src ./src
ARG TARGETARCH
RUN case "${TARGETARCH:-amd64}" in arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;; esac \
 && dotnet publish src/TetherTrade.Connector.Agent -c Release -r "$rid" -o /out \
 && mkdir -p /state

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
COPY --from=build /out/tt-connector /app/tt-connector
COPY --from=build --chown=1654:1654 /state /data
ENV TT_CONNECTOR_STATE=/data
VOLUME ["/data"]
USER 1654
ENTRYPOINT ["/app/tt-connector"]
