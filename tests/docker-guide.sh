#!/usr/bin/env bash
# The commands of docs/install/docker.md exactly as a customer types them, one word each, for InstalledAgentTests (TTC_DRIVER). The address is part of the command there, so another address
# is a new container: run it with TTC_ALLOW_STARTS_AGAIN=1. The container and the volume are called tt-connector-guide, so an agent that is really used here stays as it is.
#   TTC_IMAGE   the image to run
#   TTC_FOLDER  a folder to remember the relay in
set -euo pipefail
name=tt-connector-guide
image=${TTC_IMAGE:?}
relay=${TTC_FOLDER:?}/guide-relay
allow=${TTC_FOLDER:?}/guide-allow
start() { # more options
  docker run -d --name "$name" --restart unless-stopped -v "$name:/data" -e TT_CONNECTOR_RELAY="$(cat "$relay")" -e TT_CONNECTOR_ALLOW="$(cat "$allow")" "$@" "$image"
}
case $1 in
  install) mkdir -p "$TTC_FOLDER"; echo "$2" > "$relay"; echo "$3" > "$allow"; start -e TT_CONNECTOR_PAIRING_CODE="$4" ;;
  confirm) echo yes | docker exec -i "$name" /app/tt-connector confirm ;;
  allow) echo "$3" > "$allow"; docker rm -f "$name"; start ;;
  restart) docker restart "$name" ;;
  update) docker rm -f "$name"; start ;;
  log) docker logs --tail 100 "$name" 2>&1 || true ;;
  remove) docker rm -f "$name"; docker volume rm "$name" ;;
esac
