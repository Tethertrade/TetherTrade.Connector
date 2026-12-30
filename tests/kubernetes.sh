#!/usr/bin/env bash
# The steps of docs/install/kubernetes.md, one word each, for InstalledAgentTests (TTC_DRIVER). It makes and deletes the namespace tt-connector, so it only talks to the cluster of the file it is
# given and never to the one kubectl happens to be set to:
#   TTC_KUBECONFIG  the kubeconfig of a cluster that may be thrown away
#   TTC_IMAGE       the image to run, already in that cluster (and the same one tagged <image>-next, for the update)
#   TTC_NO_TERMINAL 1: pair with the Secret and confirm in the ConfigMap, instead of "exec"
set -euo pipefail
manifest=${TTC_MANIFEST:-$(dirname "$0")/../deploy/kubernetes/tt-connector.yaml}
image=${TTC_IMAGE:?}
k() { kubectl --kubeconfig "${TTC_KUBECONFIG:?}" "$@"; }
ns() { k -n tt-connector "$@"; }
ready() { ns rollout status deploy/tt-connector --timeout=150s; }
write() { # relay, target, more of the file
  sed -e "s|https://connect.tethertrade.io|$1|" -e "s|\"allow\": .*|\"allow\": [\"$2\"]${3:-}|" -e "s|image: ghcr.io/.*|image: $image|" "$manifest"
}
kept=${TMPDIR:-/tmp}/tt-connector-kubernetes-test
case $1 in
  install)
    mkdir -p "$kept"; printf '%s %s' "$2" "$3" > "$kept/config"
    if [ -n "${TTC_NO_TERMINAL:-}" ]; then
      k create namespace tt-connector
      ns create secret generic tt-connector-pairing --from-literal=code="$4"
      write "$2" "$3" | k apply -f -
      ready
    else
      write "$2" "$3" | k apply -f -
      ready
      ns exec deploy/tt-connector -- /app/tt-connector pair "$4"
    fi ;;
  confirm)
    if [ -n "${TTC_NO_TERMINAL:-}" ]; then read -r relay target < <(cat "$kept/config"; echo); write "$relay" "$target" ', "confirmOrganization": "Acme BV"' | k apply -f -
    else echo yes | ns exec -i deploy/tt-connector -- /app/tt-connector confirm; fi ;;
  allow) write "$2" "$3" | k apply -f - ;;
  restart) ns rollout restart deploy/tt-connector; ready ;;
  update) ns set image deploy/tt-connector "tt-connector=$image-next"; ready ;;
  log) ns get pods,pvc -o wide || true; ns describe pods | tail -40 || true; ns logs deploy/tt-connector --tail=100 || true ;;
  remove) write - - | k delete --timeout=150s -f - ;;
esac
