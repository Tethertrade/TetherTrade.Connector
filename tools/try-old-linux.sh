#!/usr/bin/env bash
# Uses the program for Linux on older systems, in containers: it is paired, connects and carries sealed calls, as in tools/try-image.sh (tests/docker.sh, driven by InstalledAgentTests).
#   tools/try-old-linux.sh <program>
set -euo pipefail
program=$(realpath "${1:?Give the program, for example out/tt-connector}")
root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d); chmod 755 "$work"
trap 'rm -rf "$work"' EXIT
mkdir "$work/image"; cp "$program" "$work/image/tt-connector"
cat > "$work/image/Dockerfile" <<'D'
ARG BASE
FROM $BASE
RUN command -v openssl >/dev/null || { if command -v dnf >/dev/null; then dnf -y -q install openssl; else apt-get -qq update && apt-get -qq install -y openssl; fi; }
RUN mkdir /data && chown 1654:1654 /data
COPY tt-connector /app/tt-connector
ENV TT_CONNECTOR_STATE=/data
VOLUME ["/data"]
USER 1654
ENTRYPOINT ["/app/tt-connector"]
D
dotnet build "$root/tests/TetherTrade.Connector.Tests" -c Release -v q
TTC_HOST=$(docker network inspect bridge --format '{{(index .IPAM.Config 0).Gateway}}')
export TTC_HOST TTC_FOLDER="$work" TTC_DRIVER="$root/tests/docker.sh"
for base in almalinux:8 ubuntu:20.04; do
  echo "== $base"
  docker build -q --build-arg "BASE=$base" -t tt-connector:old "$work/image"
  TTC_IMAGE=tt-connector:old dotnet test "$root/tests/TetherTrade.Connector.Tests" -c Release --no-build --filter FullyQualifiedName~It_is_installed --logger "console;verbosity=normal"
done
