#!/usr/bin/env bash
# The steps for Docker (docs/details.md), one word each, for InstalledAgentTests (TTC_DRIVER). The container and the volume are called tt-connector-test, so an agent that is really used here stays as it is.
#   TTC_IMAGE   the image to run
#   TTC_FOLDER  an empty folder for connector.json, at a place the Docker daemon sees too
set -euo pipefail
name=tt-connector-test
image=${TTC_IMAGE:?}
folder=${TTC_FOLDER:?}/tt-connector
start() { # relay, more options
  local relay=$1; shift
  docker run -d --name "$name" --restart unless-stopped \
    --read-only --cap-drop ALL --security-opt no-new-privileges \
    -v "$name:/data" -v "$folder:/etc/tt-connector:ro" \
    -e TT_CONNECTOR_RELAY="$relay" "$@" "$image"
}
case $1 in
  install) mkdir -p "$folder"; echo "$2" > "$folder/../relay"; echo "{ \"allow\": [\"$3\"] }" > "$folder/connector.json"; start "$2" -e TT_CONNECTOR_PAIRING_CODE="$4" ;;
  confirm) echo yes | docker exec -i "$name" /app/tt-connector confirm ;;
  allow) echo "{ \"allow\": [\"$3\"] }" > "$folder/connector.json" ;;
  restart) # it stops when it is asked to, and is not killed after a wait
    docker stop -t 20 "$name"; code=$(docker inspect "$name" --format '{{.State.ExitCode}}')
    [ "$code" = 0 ] || { echo "The agent did not stop by itself: exit code $code" >&2; exit 1; }
    docker start "$name" ;;
  update) docker rm -f "$name"; start "$(cat "$folder/../relay")" ;;
  log) docker logs --tail 100 "$name" 2>&1 || true ;;
  remove) docker rm -f "$name"; docker volume rm "$name" ;;
esac
