# TetherTrade Connector

A small program you run **inside your own network** so TetherTrade can reach a system the internet cannot: a Home Assistant at home, an Odoo or Business Central in an office, an SFTP drop, an SMTP server, a local n8n.

- The agent **dials out** (one WebSocket on port 443). Nothing connects in, so there is no port to open and no firewall rule to change.
- It reaches **only what you write in its file** (`connector.json`). Nothing the platform sends can add a target: the protocol has no such message.
- What travels is **sealed** between TetherTrade's worker and the agent (mutual TLS 1.3 inside the stream): the relay and anything in front of it carry ciphertext and cannot read it.
- Every stream it opens is written to **your own audit log**: the time, the target, the outcome and the bytes. Never the content.
- You can keep a system's token **on the agent only** (the cloud never sees it).

It is one Native AOT program (`tt-connector`, about 25 MB as a container) with no dependency outside the .NET runtime. This repository holds the whole of it: the protocol library, the agent and their tests. What changed in each version is in [CHANGELOG.md](CHANGELOG.md).

## Run it

You need a machine in your network that is always on and has Docker (a server, a NAS, a small PC; Intel/AMD or 64-bit ARM), and that may reach `https://connect.tethertrade.io` on port 443. Without Docker: see [below](#without-docker).

**1. Say what the agent may reach.** Make a folder `tt-connector` with a file `connector.json` in it. This one opens a Home Assistant and nothing else:

```json
{
  "allow": ["192.168.1.20:8123"]
}
```

Put the address and port of your own system there. A name works too, when the container can look it up; one that ends in `.local` usually can not be, so use the IP address for those.

**2. Get a pairing code.** Make a connector in the TetherTrade Portal, press *Add an agent* and copy the code. It works once, for 30 minutes.

**3. Start the agent**, from the folder that holds `tt-connector`:

```bash
docker run -d --name tt-connector --restart unless-stopped \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  -v tt-connector:/data -v "$PWD/tt-connector:/etc/tt-connector:ro" \
  -e TT_CONNECTOR_RELAY=https://connect.tethertrade.io \
  -e TT_CONNECTOR_PAIRING_CODE=<your code> \
  ghcr.io/tethertrade/tt-connector:latest
```

(In PowerShell, put it on one line without the `\`.)

**4. Check who it paired with, and say yes.** `docker logs tt-connector` shows your **organization's name and a fingerprint**. Compare them with the connector's page in the Portal: if they differ, someone else's code was used, so stop here. If they are the same:

```bash
docker run --rm -it -v tt-connector:/data ghcr.io/tethertrade/tt-connector:latest confirm
```

Until then the agent does not connect: it stops and starts again, saying so. Within a minute after your yes, `docker logs tt-connector` says `Connected to the relay` and the Portal shows the connector as online. On a machine where nobody can type, put `"confirmOrganization": "Acme BV"` (your organization's name) in `connector.json` before you start it instead.

**Keep the `tt-connector` volume** (`/data`): it holds the agent's identity key. Without it the agent has to be paired again.

### When it does not work

| `docker logs tt-connector` says | What to do |
|---|---|
| `The relay did not accept the code` | The code was used, is older than 30 minutes, or was typed wrong: make a new one in the Portal, `docker rm -f tt-connector` and start again with it |
| `Access to the path ... is denied` | The agent runs as user 1654, not as root. A folder of your own in the place of the volume must belong to that user (`chown 1654 <folder>`), and `connector.json` must be readable for it |
| `connector.json is not valid` | A typo in the file; the message says on which line (counted from 0) |
| `The allowlist is empty` | The agent runs without your file: check the folder in the second `-v` |
| Connected, but a system is not reached | Look in the audit log: `docker cp tt-connector:/data/audit.log .` The `outcome` says why (below) |

### Update

The agent never updates itself, and TetherTrade cannot update it: you decide. The Portal says when a version is too old. The pairing is in the volume, so no new code is needed:

```bash
docker pull ghcr.io/tethertrade/tt-connector:latest
docker rm -f tt-connector
```

Then the command of step 3 again, without the line with the pairing code. Use a version in the place of `latest` (`:1.0.0`) to stay on that one.

### Check what you run

Every release is built on GitHub from this repository, and signed as such. With the [GitHub CLI](https://cli.github.com):

```bash
gh attestation verify oci://ghcr.io/tethertrade/tt-connector:latest --repo Tethertrade/TetherTrade.Connector
gh attestation verify tt-connector-1.0.0-linux-x64.tar.gz --repo Tethertrade/TetherTrade.Connector
```

The [release page](https://github.com/Tethertrade/TetherTrade.Connector/releases) also has the checksums of the programs (`SHA256SUMS`) and a list of what is in the image (`...spdx.json`, an SBOM in SPDX format).

### Without Docker

Download the program for your system from the [release page](https://github.com/Tethertrade/TetherTrade.Connector/releases):

| System | File |
|---|---|
| Linux, Intel/AMD (Debian 12, Ubuntu 22.04, RHEL 9 or newer; needs OpenSSL) | `tt-connector-<version>-linux-x64.tar.gz` |
| Linux, 64-bit ARM (the same) | `tt-connector-<version>-linux-arm64.tar.gz` |
| Windows, Intel/AMD | `tt-connector-<version>-win-x64.zip` (no publisher's signature, so Windows warns the first time) |

Put `connector.json` in the folder `.tt-connector` of your home folder, with the relay's address in it (`"relay": "https://connect.tethertrade.io"`). Then `tt-connector pair <code>`, `tt-connector confirm`, and `tt-connector run`. It runs as an ordinary program: to keep it running after you sign out, start it as a service with what your system has for that (systemd, Task Scheduler).

Other commands: `status` (what the agent knows and may reach, and how old its identity key is) and `version`.

## connector.json

The agent looks for it in its state folder (`/data` in the image) and then in `/etc/tt-connector`. Comments and trailing commas are allowed. The agent reads the file again when it changes (at most once a second); a file it cannot read leaves the last good one in force. (Mount the **folder**, as above: Docker keeps showing the old version of a single mounted file when an editor replaces it.) **An empty `allow` reaches nothing**, and emptying it is how you switch the agent off from your side.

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

Environment variables do the same without a file; the relay, the state folder and the organization's name win over the file, the allowed targets are added to it: `TT_CONNECTOR_RELAY`, `TT_CONNECTOR_STATE` (default `/data` in the image, `~/.tt-connector` otherwise), `TT_CONNECTOR_CONFIG`, `TT_CONNECTOR_ALLOW` (comma separated entries), `TT_CONNECTOR_CONFIRM_ORGANIZATION`, `TT_CONNECTOR_PAIRING_CODE`.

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

The tests run the real agent against a fake relay and a fake worker (real sessions, real WebSockets, real certificates, real TCP servers on loopback). They also pass on Linux (OpenSSL): `docker run --rm -v ${PWD}:/src -w /src mcr.microsoft.com/dotnet/sdk:11.0-aot dotnet test`.

## Release

A version is published by pushing its tag (`v1.2.3`; `v1.2.3-rc.1` for a trial, which does not become `latest`) on a commit of `master`, after its text is in [CHANGELOG.md](CHANGELOG.md). [release.yml](.github/workflows/release.yml) builds and tests everything first and then waits for an approval in the environment `release`; after it the image, the programs and the protocol library on nuget.org are published. No key is stored for any of it: nuget.org trusts this workflow through a [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) policy (owner `Tethertrade`, repository `TetherTrade.Connector`, workflow file `release.yml`, environment `release`), and the environment's variable `NUGET_USER` is the nuget.org profile name of whoever made that policy.

## Not done

- **The relay is the platform's, not this repository's**: the pairing and session endpoints (`POST /v1/pair`, `wss://.../v1/agent`) are served by TetherTrade's relay. The tests here run the agent against a fake relay and a fake worker.
- **Not measured over time**: a session that stays open for days through a proxy, and throughput. The window and frame sizes are the first numbers of the design, to be changed by measurement.
- **Packaging**: no Windows installer or service, no Home Assistant add-on, no macOS or 32-bit ARM build. The Windows program has no publisher's signature.
- **HTTP/1.1 only** for agent-held credentials (HTTP/2 prior knowledge is not understood and is answered `400`); no per-request credential for raw TCP (SFTP, SMTP): those keep their credentials in the Vault.
- **The configuration changes only the allowlist, limits and audit settings while running**; the relay's address and the state folder need a restart.
- **No self-update**, on purpose: updates are yours (a new image tag).

Licence: [Apache-2.0](LICENSE).
