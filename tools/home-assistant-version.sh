#!/usr/bin/env bash
# Lets the app of Home Assistant (home-assistant/) be this version. Every Home Assistant that has the app offers it as an update within a few hours after it is on master, so only once the image is published.
#   tools/home-assistant-version.sh <version>
set -euo pipefail
version=${1:?Give the version, for example 1.2.3}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo "'$version' is not a version" >&2; exit 1; }
cd "$(dirname "$0")/../home-assistant"
trial=""; [[ "$version" != *-* ]] || trial=$'\nstage: experimental'   # Home Assistant shows a trial as one
awk -v line="version: \"$version\"$trial" '/^version: / { print line; next } !/^stage: /' config.yaml > config.new
mv config.new config.yaml
cp ../CHANGELOG.md CHANGELOG.md   # Home Assistant shows it with the update
