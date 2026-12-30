#!/usr/bin/env bash
# Uses an image the way a customer does, in Docker, as Home Assistant starts it and in a Kubernetes cluster (k3s in a container, removed afterwards), with a fake relay and a real target: tests/docker.sh,
# tests/docker-guide.sh, tests/home-assistant.sh and tests/kubernetes.sh, driven by InstalledAgentTests. For a Linux machine with Docker, kubectl and the .NET SDK; CI runs it for every architecture.
#   tools/try-image.sh <image>       tt-connector:1.2.3, with tt-connector-home-assistant:1.2.3 next to it (tools/build-image.sh makes both)
set -euo pipefail
image=${1:?Give the image, for example tt-connector:1.2.3}
k3s=rancher/k3s:v1.37.4-k3s1@sha256:df13d70f3ae9f8b4fc60516ef6c78d6f7da7367e41016611ed9a7f2e9b804f9a
cluster=tt-connector-try
network=tt-connector-app-try
work=$(mktemp -d)
trap 'docker rm -f "$cluster" >/dev/null 2>&1 || true; docker network rm "$network" >/dev/null 2>&1 || true; rm -rf "$work"' EXIT
root=$(cd "$(dirname "$0")/.." && pwd)

docker tag "$image" "$image-next"   # what an update goes to
# The cluster looks for a changed ConfigMap every 5 seconds, not every minute, so that the test does not wait for it.
docker run -d --name "$cluster" --privileged --tmpfs /run --tmpfs /var/run "$k3s" \
  server --disable traefik,metrics-server,servicelb --kubelet-arg=sync-frequency=5s >/dev/null
dotnet build "$root/tests/TetherTrade.Connector.Tests" -c Release -v q

TTC_HOST=$(docker network inspect bridge --format '{{(index .IPAM.Config 0).Gateway}}')
export TTC_HOST TTC_FOLDER="$work" TTC_KUBECONFIG="$work/kubeconfig"
try() { # script, image
  TTC_DRIVER="$root/tests/$1" TTC_IMAGE="$2" dotnet test "$root/tests/TetherTrade.Connector.Tests" -c Release --no-build --filter FullyQualifiedName~InstalledAgentTests --logger "console;verbosity=detailed"
}
chmod 755 "$work"   # the agent in the container is another user
try docker.sh "$image"
TTC_ALLOW_STARTS_AGAIN=1 try docker-guide.sh "$image"

# The network of Home Assistant, and the app's own AppArmor profile where this machine has AppArmor.
docker network create --subnet 172.30.32.0/23 --ip-range 172.30.33.0/24 --gateway 172.30.32.1 "$network" >/dev/null
profile=""
if [ "$(cat /sys/module/apparmor/parameters/enabled 2>/dev/null)" = Y ]; then sudo -n apparmor_parser -r "$root/home-assistant/apparmor.txt"; profile=tethertrade_connector; fi
TTC_HOST=172.30.32.1 TTC_NETWORK="$network" TTC_APPARMOR="$profile" TTC_ALLOW_STARTS_AGAIN=1 try home-assistant.sh "tt-connector-home-assistant:${image#*:}"

for _ in $(seq 60); do docker exec "$cluster" kubectl -n default get serviceaccount default >/dev/null 2>&1 && break; sleep 2; done
docker save "$image" "$image-next" | docker exec -i "$cluster" ctr -n k8s.io images import - >/dev/null
address=$(docker inspect "$cluster" --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}')
docker exec "$cluster" cat /etc/rancher/k3s/k3s.yaml | sed "s|127.0.0.1:6443|$address:6443|" > "$TTC_KUBECONFIG"
chmod 600 "$TTC_KUBECONFIG"
try kubernetes.sh "docker.io/library/$image"
TTC_NO_TERMINAL=1 try kubernetes.sh "docker.io/library/$image"
