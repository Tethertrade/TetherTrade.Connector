#!/usr/bin/env bash
# The app of Home Assistant, started the way its Supervisor does it (supervisor/docker/app.py), one word each, for InstalledAgentTests (TTC_DRIVER): root, with a /data and an options.json that are root's alone, on the
# network 172.30.32.0/23, and a page that only 172.30.32.2 may open. Everything is called tt-connector-app-test. Start the test with TTC_ALLOW_STARTS_AGAIN=1: Home Assistant starts an app again for changed options.
#   TTC_IMAGE   the image to run (docker build --target home-assistant)
#   TTC_FOLDER  a folder to remember the options in
#   TTC_NETWORK the network, which must exist (tools/try-image.sh makes it)
#   TTC_APPARMOR the name of the AppArmor profile, when this machine has loaded it (home-assistant/apparmor.txt)
set -euo pipefail
name=tt-connector-app-test
image=${TTC_IMAGE:?}
network=${TTC_NETWORK:?}
kept=${TTC_FOLDER:?}/app
helper=curlimages/curl:8.24.0@sha256:7e4453d5b75226300a567e6b7b865d8c0da503d1550bbf5cd57849d69c8d9d4c
write() { # relay, target, code: as Supervisor writes it (utils/json.py)
  printf '{"pairing_code":"%s","allow":["%s"],"relay":"%s"}' "$3" "$2" "$1" |
    docker run --rm -i --user 0 -v "$name:/data" --entrypoint sh "$helper" -c 'chown 0:0 /data && chmod 755 /data && cat > /data/options.json && chmod 600 /data/options.json'
}
start() { docker run -d --name "$name" --network "$network" --tmpfs /dev/shm -e TZ=Europe/Amsterdam -e SUPERVISOR_TOKEN=not-used -v "$name:/data" ${TTC_APPARMOR:+--security-opt "apparmor=$TTC_APPARMOR"} "$image"; }
stop() { # it stops when it is asked to, and is not killed after a wait
  docker stop -t 20 "$name"; code=$(docker inspect "$name" --format '{{.State.ExitCode}}')
  [ "$code" = 0 ] || { echo "The app did not stop by itself: exit code $code" >&2; exit 1; }
  docker rm "$name"
}
page() { # the address to come from, more of curl
  local from=$1 to; shift
  to=$(docker inspect "$name" --format "{{(index .NetworkSettings.Networks \"$network\").IPAddress}}")
  docker run --rm --network "$network" --ip "$from" "$helper" -sS --max-time 10 "$@" "http://$to:8099/"
}
case $1 in
  install)
    mkdir -p "$kept"; echo "$4" > "$kept/code"
    write http://172.30.32.1:9 "$3" "$4"; start   # nobody answers there: the app keeps running and its page says so
    for _ in $(seq 20); do page 172.30.32.2 2>/dev/null | grep "could not be reached" >/dev/null && break; sleep 1; done
    page 172.30.32.2 | grep "could not be reached" >/dev/null || { echo "The page does not say what is wrong" >&2; exit 1; }
    stop; write "$2" "$3" "$4"; start ;;
  confirm)
    [ "$(page 172.30.32.9 -o /dev/null -w '%{http_code}')" = 403 ] || { echo "Another app may open the page" >&2; exit 1; }
    shown=$(page 172.30.32.2)
    field() { sed -n "s/.*name=\"$1\" value=\"\([^\"]*\)\".*/\1/p" <<< "$shown"; }
    fingerprint=$(field fingerprint)
    [[ "$shown" == *"Acme BV"* && -n "$fingerprint" ]] || { echo "The page does not show what to compare: $shown" >&2; exit 1; }
    page 172.30.32.2 --data-urlencode "organization=Acme BV" --data-urlencode "fingerprint=$fingerprint" | grep "belongs to" >/dev/null
    # The agent is not root any more, and what it keeps is its own.
    docker top "$name" -o uid,pid,cmd | grep '^ *1654 ' >/dev/null || { docker top "$name" -o uid,pid,cmd; echo "The agent still runs as root" >&2; exit 1; } ;;
  allow) stop; write "$2" "$3" "$(cat "$kept/code")"; start ;;
  restart) stop; start ;;
  update) # and a backup that was put back, with everything in it root's
    stop; docker run --rm --user 0 -v "$name:/data" --entrypoint sh "$helper" -c 'chown -R 0:0 /data && chmod 644 /data/connector/*'; start ;;
  log) docker logs --tail 100 "$name" 2>&1 || true ;;
  remove) docker rm -f "$name"; docker volume rm "$name" ;;
esac
