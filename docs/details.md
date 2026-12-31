# Details

For who wants to know more than the [install guides](../README.md#install) say.

## The service

`tt-connector setup` does the same as these commands, which a script can use (Mac and Linux: with `sudo`; Windows: in a PowerShell of an administrator):

```bash
tt-connector service install --allow 192.168.1.20:8123    # again with a newer program: the update; the pairing and the configuration stay
tt-connector pair <your code>
tt-connector confirm                                      # confirm --yes does not ask
tt-connector status
tt-connector service uninstall                            # keeps the pairing and the configuration; --purge removes them too
```

| | Linux | Mac | Windows |
|---|---|---|---|
| What it may reach (`connector.json`; a change is read while it runs) | `/etc/tt-connector/` | `/etc/tt-connector/` | `C:\ProgramData\Tethertrade Connector\` |
| The key, the pairing and `audit.log` | `/var/lib/tt-connector/` | `/var/db/tt-connector/` | `C:\ProgramData\Tethertrade Connector\` |
| What it says | `journalctl -u tt-connector` | `/var/db/tt-connector/agent.log` | `C:\ProgramData\Tethertrade Connector\agent.log` |
| The program | `/usr/local/bin/tt-connector` | `/opt/tt-connector/tt-connector` | `C:\Program Files\Tethertrade Connector\` |

Without a service: `tt-connector run` in a window does the same for as long as the window is open. The files are then in `.tt-connector` in your home folder; put `connector.json` there, with `"relay": "https://connect.tethertrade.io"` in it.

It never updates itself, and Tethertrade cannot update it: you decide. The Portal says when a version is too old.

**Where nobody can type "confirm"**: put `"confirmOrganization": "Acme BV"` (your organization's name, as the Portal shows it) in `connector.json`. That is your yes, given beforehand, and only to an organization of that name.

## Docker

With the addresses in a file (`tt-connector/connector.json` in the folder you are in) instead of in the command, a change needs no restart. This command also takes every right from the container that it does not need:

```bash
docker run -d --name tt-connector --restart unless-stopped \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  -v tt-connector:/data -v "$PWD/tt-connector:/etc/tt-connector:ro" \
  -e TT_CONNECTOR_RELAY=https://connect.tethertrade.io \
  -e TT_CONNECTOR_PAIRING_CODE=<your code> \
  ghcr.io/tethertrade/tt-connector:latest
```

The agent runs as user 1654, not as root. A folder of your own in the place of the volume must belong to that user (`chown 1654 <folder>`), and `connector.json` must be readable for it. A name that ends in `.local` usually cannot be looked up in a container: use the IP address. Use a version in the place of `latest` (`:1.0.0`) to stay on that one.

## Home Assistant

The app is the folder [home-assistant](../home-assistant): the image `ghcr.io/tethertrade/tt-connector-home-assistant`, which is the image above with two differences.

- Home Assistant gives the options and the folder `/data` to root only. So the agent starts as root, reads the options, makes `/data/connector` and becomes user 1654 before it does anything else.
- It has a page (port 8099, inside Home Assistant only) that shows the company's name and the fingerprint, with a button for your yes. Home Assistant shows it to administrators only; the agent answers nobody but Home Assistant itself (`172.30.32.2`). The button sends back the name and the fingerprint it showed, and counts only when they are still those of the pairing.

It may reach `homeassistant:8123` and `homeassistant:80`, which are Home Assistant itself (a new Home Assistant uses port 80), and what you add. It needs no right in Home Assistant, opens no port on your network, and an AppArmor profile keeps it to its own files. The audit log goes to the **Log** tab. A token on the agent (`inject`) is not possible here: take Docker for that. A backup of the app holds its key: restore it on one machine only.

## Kubernetes

It makes a namespace `tt-connector` with one pod (never two: one agent is one identity), a volume of 1 GB from the cluster's default storage class for the key and the audit log, and a ConfigMap with `connector.json`. The pod runs as an ordinary user on a read-only file system without any capability, and gets no access to the cluster's own API. What the agent may reach is reached from the pod: a network policy or firewall of the cluster has to let it.

**Without a terminal** (GitOps, a pipeline): put your organization's name, as the Portal shows it, in the ConfigMap (`"confirmOrganization": "Acme BV"`), and the code in a Secret before you apply the manifest:

```bash
kubectl create namespace tt-connector
kubectl -n tt-connector create secret generic tt-connector-pairing --from-literal=code=<your code>
kubectl apply -f tt-connector-1.0.0-kubernetes.yaml
```

The code works once; after pairing the Secret may be deleted. (`kubectl apply` warns once that it did not make the namespace itself; that is fine.)

## Check what you run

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

What is checked, and by whom, is in [docs/protocol.md](protocol.md). The short version: a stolen pairing code is useless after one use and 30 minutes; the agent's private key never leaves its machine; the relay cannot read a stream, cannot add a target, and cannot send the agent code; a worker is trusted by its certificate (15 minutes, signed by the platform's stream authority, naming the connector), and the agent is trusted by the identity key the Vault pinned at pairing.

## Not done

- **The relay is the platform's, not this repository's**: the pairing and session endpoints (`POST /v1/pair`, `wss://.../v1/agent`) are served by Tethertrade's relay. The tests here run the agent against a fake relay and a fake worker.
- **Not measured over time**: a session that stays open for days through a proxy, and throughput. The window and frame sizes are the first numbers of the design, to be changed by measurement.
- **Windows 10 and Windows Server 2016 and 2019** have no TLS 1.3 of their own, so the program brings its own ([Bouncy Castle](https://www.bouncycastle.org/csharp/), as on macOS). That is tested on a newer Windows that is told to do the same, not on those systems themselves.
- **Packaging**: no installer with a window, no program for Alpine or 32-bit ARM (on Alpine the container works). The program for Windows has no publisher's signature and the one for macOS is not notarized by Apple.
- **HTTP/1.1 only** for agent-held credentials (HTTP/2 prior knowledge is not understood and is answered `400`); no per-request credential for raw TCP (SFTP, SMTP): those keep their credentials in the Vault.
- **The configuration changes only the allowlist, limits and audit settings while running**; the relay's address and the state folder need a restart.
- **No self-update**, on purpose: updates are yours (a new image tag).
