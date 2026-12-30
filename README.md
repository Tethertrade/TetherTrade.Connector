# Tethertrade Connector

A small program you run **inside your own network** so Tethertrade can reach a system the internet cannot: a Home Assistant at home, an Odoo or Business Central in an office, an SFTP drop, an SMTP server, a local n8n.

- The agent **dials out** (one WebSocket on port 443). Nothing connects in, so there is no port to open and no firewall rule to change.
- It reaches **only what you write in its file** (`connector.json`). Nothing the platform sends can add a target: the protocol has no such message.
- What travels is **sealed** between Tethertrade's worker and the agent (mutual TLS 1.3 inside the stream): the relay and anything in front of it carry ciphertext and cannot read it.
- Every stream it opens is written to **your own audit log**: the time, the target, the outcome and the bytes. Never the content.
- You can keep a system's token **on the agent only** (the cloud never sees it).

It is one Native AOT program (`tt-connector`, about 25 MB as a container) with nothing in it besides .NET; the one for macOS also has [Bouncy Castle](https://www.bouncycastle.org/csharp/), because macOS cannot do this TLS handshake itself. This repository holds the whole of it: the protocol library, the agent and their tests. What changed in each version is in [CHANGELOG.md](CHANGELOG.md).

## Run it

You need a machine in your network that is always on and may reach `https://connect.tethertrade.io` on port 443. Any of these will do:

| Your machine | How |
|---|---|
| Has Docker (a server, a NAS, a small PC; Intel/AMD or 64-bit ARM) | [Docker](#docker) |
| Linux with systemd: Debian 12, Ubuntu 22.04, RHEL 9 or newer, Raspberry Pi OS (64-bit) | [A service on Linux](#linux) |
| A Mac with macOS 14 or newer (Apple silicon or Intel) | [A service on a Mac](#mac) |
| Windows (Intel/AMD or ARM) | [A service on Windows](#windows) |
| A Kubernetes cluster | [Kubernetes](#kubernetes) |

Everywhere it is the same four steps: say what the agent may reach, start it, **pair** it with a code from Tethertrade, and **confirm** that it paired with your organization. The examples open a Home Assistant at `192.168.1.20:8123` and nothing else: put the address and port of your own system there.

**The pairing code**: make a connector in the Tethertrade Portal, press *Add an agent* and copy the code. It works once, for 30 minutes.

**The confirmation**: the agent shows your **organization's name and a fingerprint**. Compare them with the connector's page in the Portal: if they differ, someone else's code was used, so stop there and remove the agent. Until you confirm, the agent waits and connects to nothing.

### Docker

Make a folder `tt-connector` with a file `connector.json` in it:

```json
{
  "allow": ["192.168.1.20:8123"]
}
```

A name works too, when the container can look it up; one that ends in `.local` usually can not be, so use the IP address for those. Start the agent from the folder that holds `tt-connector`, and confirm:

```bash
docker run -d --name tt-connector --restart unless-stopped \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  -v tt-connector:/data -v "$PWD/tt-connector:/etc/tt-connector:ro" \
  -e TT_CONNECTOR_RELAY=https://connect.tethertrade.io \
  -e TT_CONNECTOR_PAIRING_CODE=<your code> \
  ghcr.io/tethertrade/tt-connector:latest
docker exec -it tt-connector /app/tt-connector confirm
```

(In PowerShell, put the first command on one line without the `\`.) A few seconds after your yes, `docker logs tt-connector` says `Connected to the relay` and the Portal shows the connector as online.

**Keep the `tt-connector` volume** (`/data`): it holds the agent's identity key. Without it the agent has to be paired again.

Update (the pairing is in the volume, so no new code is needed), and remove:

```bash
docker pull ghcr.io/tethertrade/tt-connector:latest
docker rm -f tt-connector        # then the "docker run" above again, without the line with the pairing code

docker rm -f tt-connector && docker volume rm tt-connector     # remove it for good
```

Use a version in the place of `latest` (`:1.0.0`) to stay on that one.

### Linux

For 64-bit ARM (a Raspberry Pi), write `linux-arm64` in the place of `linux-x64`. OpenSSL must be there; nearly every Linux has it.

```bash
curl -fLO https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-linux-x64.tar.gz
tar -xzf tt-connector-1.0.0-linux-x64.tar.gz
cd tt-connector-1.0.0-linux-x64
sudo ./tt-connector service install --allow 192.168.1.20:8123
sudo ./tt-connector pair <your code>
sudo ./tt-connector confirm
```

`service install` makes a systemd service under an account of its own that can read its configuration, write its own folder, and nothing else. It starts with the machine and runs when nobody is signed in.

### Mac

For a Mac with an Intel processor, write `osx-x64` in the place of `osx-arm64`.

```bash
curl -fLO https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-osx-arm64.tar.gz
tar -xzf tt-connector-1.0.0-osx-arm64.tar.gz
cd tt-connector-1.0.0-osx-arm64
sudo ./tt-connector service install --allow 192.168.1.20:8123
sudo ./tt-connector pair <your code>
sudo ./tt-connector confirm
```

This makes a launchd service (a daemon) under an account of its own. It starts with the Mac and runs when nobody is signed in; a Mac that sleeps does not serve anything, so switch sleep off in *System Settings, Energy*.

The program is not notarized by Apple yet. Downloaded with `curl`, as above, it starts. Downloaded with a browser, macOS says that Apple could not check it and does not start it: use the commands above, or, after you [checked it](#check-what-you-run), `xattr -d com.apple.quarantine tt-connector` in the unpacked folder.

### Windows

Open PowerShell with *Run as administrator*. For a PC with an ARM processor, write `win-arm64` in the place of `win-x64`.

```powershell
cd $HOME
curl.exe -fLO https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-win-x64.zip
Expand-Archive tt-connector-1.0.0-win-x64.zip .
cd tt-connector-1.0.0-win-x64
.\tt-connector.exe service install --allow 192.168.1.20:8123
.\tt-connector.exe pair <your code>
.\tt-connector.exe confirm
```

This makes a Windows service ("Tethertrade Connector" in *Services*) under an account of its own without rights to anything else. It starts with Windows and runs when nobody is signed in.

The program has no publisher's signature yet. Downloaded with `curl.exe`, as above, it normally just starts. Downloaded with a browser, Windows may say that it protected your PC: *More info*, *Run anyway*, after you [checked it](#check-what-you-run). Where *Smart App Control* is on (some new Windows 11 PCs), Windows does not start a program without a signature at all, and there is no exception for one program: use Docker or another machine there.

### The service: change, update, remove

The same on Linux, a Mac and Windows (there: `.\tt-connector.exe`, in a PowerShell of an administrator, without `sudo`):

| | |
|---|---|
| See what it knows and may reach | `sudo ./tt-connector status` |
| Update | Unpack the newer version and, in its folder, `sudo ./tt-connector service install`. The pairing and the configuration stay |
| Remove, and keep the pairing and the configuration | `sudo ./tt-connector service uninstall` |
| Remove everything | `sudo ./tt-connector service uninstall --purge` |

| | Linux | Mac | Windows |
|---|---|---|---|
| What it may reach (`connector.json`; a change is read while it runs) | `/etc/tt-connector/` | `/etc/tt-connector/` | `C:\ProgramData\Tethertrade Connector\` |
| The key, the pairing and `audit.log` | `/var/lib/tt-connector/` | `/var/db/tt-connector/` | `C:\ProgramData\Tethertrade Connector\` |
| What it says | `journalctl -u tt-connector` | `/var/db/tt-connector/agent.log` | `C:\ProgramData\Tethertrade Connector\agent.log` |
| The program | `/usr/local/bin/tt-connector` | `/opt/tt-connector/tt-connector` | `C:\Program Files\Tethertrade Connector\` |

Without a service: `tt-connector run` in a window does the same for as long as the window is open. The files are then in `.tt-connector` in your home folder; put `connector.json` there, with `"relay": "https://connect.tethertrade.io"` in it.

### Kubernetes

Download the manifest, put the address and port of your own system in its `allow`, and:

```bash
curl -fLO https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-kubernetes.yaml
# edit "allow" in the file
kubectl apply -f tt-connector-1.0.0-kubernetes.yaml
kubectl -n tt-connector rollout status deploy/tt-connector
kubectl -n tt-connector exec deploy/tt-connector -- /app/tt-connector pair <your code>
kubectl -n tt-connector exec -it deploy/tt-connector -- /app/tt-connector confirm
```

It makes a namespace `tt-connector` with one pod (never two: one agent is one identity), a volume of 1 GB from the cluster's default storage class for the key and the audit log, and a ConfigMap with `connector.json`. The pod runs as an ordinary user on a read-only file system without any capability, and gets no access to the cluster's own API. What the agent may reach is reached from the pod: a network policy or firewall of the cluster has to let it.

**Without a terminal** (GitOps, a pipeline): put your organization's name, as the Portal shows it, in the ConfigMap (`"confirmOrganization": "Acme BV"`), and the code in a Secret before you apply the manifest:

```bash
kubectl create namespace tt-connector
kubectl -n tt-connector create secret generic tt-connector-pairing --from-literal=code=<your code>
kubectl apply -f tt-connector-1.0.0-kubernetes.yaml
```

The code works once; after pairing the Secret may be deleted. (`kubectl apply` warns once that it did not make the namespace itself; that is fine.)

Change what it may reach: edit the ConfigMap (`kubectl -n tt-connector edit configmap tt-connector`, or your file and apply it again); the agent reads it within a minute or two, without a restart. Update, and remove (this deletes the volume with the key too):

```bash
kubectl -n tt-connector set image deploy/tt-connector tt-connector=ghcr.io/tethertrade/tt-connector:1.1.0
kubectl delete namespace tt-connector
```

### Where nobody can type "confirm"

Put `"confirmOrganization": "Acme BV"` (your organization's name, as the Portal shows it) in `connector.json`. That is your yes, given beforehand, and only to an organization of that name. It works in every way of running it.

### When it does not work

Where to look: `docker logs tt-connector`, `kubectl -n tt-connector logs deploy/tt-connector`, or the place in the table of the service.

| It says | What to do |
|---|---|
| `The relay did not accept the code` | The code was used, is older than 30 minutes, or was typed wrong: make a new one in the Portal and pair again (Docker: `docker rm -f tt-connector` and start again with it) |
| `nobody has said yes yet` | Compare the name and the fingerprint with the Portal, and `confirm` |
| `This needs an administrator` | Put `sudo` in front of it; on Windows, open PowerShell with *Run as administrator* |
| `Access to the path ... is denied` (Docker) | The agent runs as user 1654, not as root. A folder of your own in the place of the volume must belong to that user (`chown 1654 <folder>`), and `connector.json` must be readable for it |
| `connector.json is not valid` | A typo in the file; the message says on which line (counted from 0) |
| `The allowlist is empty` | The agent runs without your file, or `allow` is empty in it. Docker: check the folder in the second `-v` |
| Connected, but a system is not reached | Look in the audit log (Docker: `docker cp tt-connector:/data/audit.log .`). The `outcome` says why (below) |

The agent never updates itself, and Tethertrade cannot update it: you decide. The Portal says when a version is too old.

### Check what you run

Every release is built on GitHub from this repository, and signed as such. With the [GitHub CLI](https://cli.github.com):

```bash
gh attestation verify oci://ghcr.io/tethertrade/tt-connector:latest --repo Tethertrade/TetherTrade.Connector
gh attestation verify tt-connector-1.0.0-linux-x64.tar.gz --repo Tethertrade/TetherTrade.Connector
```

The [release page](https://github.com/Tethertrade/TetherTrade.Connector/releases) also has the checksums of the files (`SHA256SUMS`) and a list of what is in the image (`...spdx.json`, an SBOM in SPDX format).

## connector.json

The agent looks for it in its state folder (`/data` in the image) and then in `/etc/tt-connector`; the service of Linux and macOS reads only the last. Comments and trailing commas are allowed. The agent reads the file again when it changes (at most once a second); a file it cannot read leaves the last good one in force. (Mount the **folder**, as above: Docker keeps showing the old version of a single mounted file when an editor replaces it.) **An empty `allow` reaches nothing**, and emptying it is how you switch the agent off from your side.

```jsonc
{
  "relay": "https://connect.tethertrade.io",
  "allow": [
    "homeassistant.local:8123",          // a name: the agent resolves it and checks every address it gets
    "192.168.1.20:5678",                 // an address and a port
    "10.0.5.0/24:22",                    // a network and a port
    "erp.corp.example:7048-7049",        // a port range
    "api.bank.example:443",              // a public host: you get a fixed outgoing address (for banks that restrict API keys by IP)

    // The second credential mode: the token stays here, the cloud never sees it.
    { "target": "192.168.1.30:8123", "tls": false,
      "inject": { "header": "Authorization", "value": "Bearer ${file:/data/ha-token}" },
      "methods": ["GET", "POST"], "paths": ["/api/*"] }
  ],
  "maxStreams": 64, "opensPerSecond": 20,
  "rotateKeyAfterDays": 90,                      // the agent replaces its identity key by itself when it is this old (0: only when asked in the Portal)
  "audit": { "path": "/data/audit.log", "maxBytes": 10485760, "keep": 5 },   // "-" writes to the console
  "confirmOrganization": "Acme BV"
}
```

Environment variables do the same without a file; the relay, the state folder and the organization's name win over the file, the allowed targets are added to it: `TT_CONNECTOR_RELAY`, `TT_CONNECTOR_STATE` (default `/data` in the image, the service's folder where it is installed, `~/.tt-connector` otherwise), `TT_CONNECTOR_CONFIG`, `TT_CONNECTOR_LOG` (a file for what it says, in the place of the console), `TT_CONNECTOR_ALLOW` (comma separated entries), `TT_CONNECTOR_CONFIRM_ORGANIZATION`, `TT_CONNECTOR_PAIRING_CODE`.

How an open is decided, in this order, and nowhere else:

1. A name or address **and** a port must match an entry. A name that matches no entry is not even resolved.
2. The agent resolves the name itself and checks **every** address it got: a name that resolves to an address no entry covers is refused (DNS rebinding cannot turn an allowed name into somewhere else). It connects to the address it checked, never to the name again.
3. Loopback (the agent's own host), link-local (including the cloud metadata address `169.254.169.254`), multicast and unspecified addresses are **never** reached through a name or a network entry. Only an entry that names that exact address opens them.
4. At most `maxStreams` at once and `opensPerSecond` opens a second, so a hostile platform cannot use the agent to scan a permitted network.

### Credentials at the agent

With `inject`, the system's token lives only in this file (or a file or variable it points to: `${file:/path}`, `${env:NAME}`, read each time a stream opens, so a rotated secret needs no restart). The platform's connection holds only a placeholder; the agent replaces the header on every request, can limit the methods and paths, and answers `403` to anything else without touching the system (a path with `..`, an encoded dot or slash, or a backslash never matches a limit). It reads requests strictly and refuses with `400` anything a system could read differently from the agent (conflicting lengths, a bare line feed, an unknown upgrade). This works for HTTP/1.1; a WebSocket gets the header on its upgrade request and its frames are not read. Add `"tls": true` (and `"tlsFingerprint"` for a certificate of its own) when the system speaks HTTPS: the agent then does the TLS to the system, so the token is never in the clear on your network either.

## The audit log

One JSON line per stream, rotated by size (`maxBytes`, `keep`):

```json
{"time":"2026-12-09T08:00:00Z","event":"stream","target":"homeassistant.local:8123","entry":"homeassistant.local:8123","outcome":"closed","bytesToTarget":412,"bytesFromTarget":9120,"durationMs":182.4,"organization":"org-1"}
```

`outcome` is `closed`, `denied`, `dns`, `unreachable`, `timeout`, `sealed-failed` (the other side's certificate was not acceptable: no byte reached the system), `error` or `cancelled`. `organization` is the organization the call acted for, read from the worker's certificate.

## Security properties

What is checked, and by whom, is in [docs/protocol.md](docs/protocol.md). The short version: a stolen pairing code is useless after one use and 30 minutes; the agent's private key never leaves its machine; the relay cannot read a stream, cannot add a target, and cannot send the agent code; a worker is trusted by its certificate (15 minutes, signed by the platform's stream authority, naming the connector), and the agent is trusted by the identity key the Vault pinned at pairing.

## Build and test

```powershell
dotnet build TetherTrade.Connector.slnx
dotnet test TetherTrade.Connector.slnx
docker build -t tt-connector .      # Native AOT, in the SDK's AOT image
```

The tests run the real agent against a fake relay and a fake worker (real sessions, real WebSockets, real certificates, real TCP servers on loopback). They also run on Linux: `docker run --rm -v ${PWD}:/src -w /src mcr.microsoft.com/dotnet/sdk:11.0-aot dotnet test`.

`InstalledAgentTests` does what a customer does with the finished program: install, pair, confirm, use, change, restart, update, remove. It changes the machine, so it runs only when it is told to; CI does it as a service on Linux, macOS and Windows, and with the image in Docker and in Kubernetes (`tools/try-image.sh`).

## Release

A version is published by pushing its tag (`v1.2.3`; `v1.2.3-rc.1` for a trial, which does not become `latest`) on a commit of `master`, after its text is in [CHANGELOG.md](CHANGELOG.md). [release.yml](.github/workflows/release.yml) builds and tests everything first and then waits for an approval in the environment `release`; after it the image, the programs and the protocol library on nuget.org are published. No key is stored for any of it: nuget.org trusts this workflow through a [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) policy (owner `Tethertrade`, repository `TetherTrade.Connector`, workflow file `release.yml`, environment `release`), and the environment's variable `NUGET_USER` is the nuget.org profile name of whoever made that policy.

## Not done

- **The relay is the platform's, not this repository's**: the pairing and session endpoints (`POST /v1/pair`, `wss://.../v1/agent`) are served by Tethertrade's relay. The tests here run the agent against a fake relay and a fake worker.
- **Not measured over time**: a session that stays open for days through a proxy, and throughput. The window and frame sizes are the first numbers of the design, to be changed by measurement.
- **Packaging**: no installer with a window, no Home Assistant add-on, no program for Alpine or 32-bit ARM (on Alpine the container works). The program for Windows has no publisher's signature and the one for macOS is not notarized by Apple.
- **HTTP/1.1 only** for agent-held credentials (HTTP/2 prior knowledge is not understood and is answered `400`); no per-request credential for raw TCP (SFTP, SMTP): those keep their credentials in the Vault.
- **The configuration changes only the allowlist, limits and audit settings while running**; the relay's address and the state folder need a restart.
- **No self-update**, on purpose: updates are yours (a new image tag).

Licence: [Apache-2.0](LICENSE).
