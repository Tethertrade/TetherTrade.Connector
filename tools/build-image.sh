#!/usr/bin/env bash
# Builds the agent's image and the one of the app for Home Assistant for the architecture of this machine, and starts them. Used by CI and by the release, so both build the same way.
#   tools/build-image.sh <version> [archive]
# With an archive name (image.tar) it also writes each image, its SBOM and its build provenance as an OCI archive (image.tar and home-assistant-image.tar): what the release publishes. Nothing is pushed here.
set -euo pipefail

version=${1:?Give the version, for example 1.2.3}
archive=${2:-}
image=tt-connector:$version
app=tt-connector-home-assistant:$version

# BuildKit and the SBOM scanner are pinned like the actions of the workflows: by digest, with the version next to it.
buildkit=moby/buildkit:v0.35.2@sha256:806a47f64ca083ba5729962932a9a5221cce2caf09948e20e671161835091f0c
scanner=docker/buildkit-syft-scanner:1.13.0@sha256:a190379321cf51fba8c284a1834555b55e7bf58d577d574db23370461defc430

builder=tt-connector-build
docker buildx inspect "$builder" >/dev/null 2>&1 || docker buildx create --name "$builder" --driver docker-container --driver-opt "image=$buildkit" >/dev/null

docker buildx build --builder "$builder" --build-arg "VERSION=$version" --tag "$image" --load .
docker buildx build --builder "$builder" --build-arg "VERSION=$version" --target home-assistant --tag "$app" --load .

# It starts without root, without capabilities and on a read-only file system, and it says the version it was built as.
run=(docker run --rm --read-only --cap-drop ALL --security-opt no-new-privileges)
for built in "$image" "$app"; do
  said=$("${run[@]}" "$built" version)
  [ "$said" = "$version" ] || { echo "The image $built says it is version '$said', not '$version'" >&2; exit 1; }
done
"${run[@]}" -e TT_CONNECTOR_ALLOW=homeassistant.local:8123 "$image" status

write() { # archive, more options
  local archive=$1; shift
  docker buildx build --builder "$builder" --build-arg "VERSION=$version" "$@" \
    --attest "type=sbom,generator=$scanner" --attest type=provenance,mode=max \
    --output "type=oci,dest=$archive" .
}
if [ -n "$archive" ]; then
  write "$archive"
  write "home-assistant-$archive" --target home-assistant
fi
