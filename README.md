# TetherTrade Connector

A small program you run **inside your own network** so TetherTrade can reach a system the internet cannot: a Home Assistant at home, an Odoo or Business Central in an office, an SFTP drop, an SMTP server, a local n8n.

- The agent **dials out** (one WebSocket on port 443). Nothing connects in, so there is no port to open and no firewall rule to change.
- It reaches **only what you write in its file** (`connector.json`). Nothing the platform sends can add a target: the protocol has no such message.
- What travels is **sealed** between TetherTrade's worker and the agent (mutual TLS 1.3 inside the stream): the relay and anything in front of it carry ciphertext and cannot read it.
- Every stream it opens is written to **your own audit log**: the time, the target, the outcome and the bytes. Never the content.
- You can keep a system's token **on the agent only** (the cloud never sees it).

It is one Native AOT program (`tt-connector`, about 25 MB as a container) with no dependency outside the .NET runtime. This folder holds the whole of it: the protocol library, the agent and their tests. It builds on its own.

## Run it

Make a connector in the Portal, press *Add an agent* and copy the pairing code (valid 30 minutes, one use).

```powershell
docker build -t tt-connector connector       # until the image is published
docker run -d --name tt-connector --restart unless-stopped `
  -v tt-connector:/data -v ${PWD}/connector.json:/data/connector.json:ro `
  -e TT_CONNECTOR_RELAY=https://connect.example.com `
  -e TT_CONNECTOR_PAIRING_CODE=ABCD-1234 `
  tt-connector
```

The first start pairs: the agent prints the **organization's name and a fingerprint**. Compare them with the Portal's page for the connector (if they differ, someone else's code was used) and then say yes, either by putting the organization's name in the file (`"confirmOrganization": "Acme BV"`) or by running `docker run --rm -it -v tt-connector:/data tt-connector confirm` against the same volume. Until then the agent does not connect (the container exits and restarts, saying so). Keep the `/data` volume: it holds the agent's identity key. Without it the agent has to be paired again.

Without Docker, run `tt-connector pair <code>`, `tt-connector confirm`, then `tt-connector run` (the default command). Other commands: `status` (what the agent knows and may reach), `version`.

## connector.json

Comments and trailing commas are allowed. The agent reads the file again when it changes (at most once a second); a file it cannot read leaves the last good one in force. **An empty `allow` reaches nothing**, and emptying it is how you switch the agent off from your side.

```jsonc
{
  "relay": "https://connect.example.com",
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
  "audit": { "path": "/data/audit.log", "maxBytes": 10485760, "keep": 5 },   // "-" writes to the console
  "confirmOrganization": "Acme BV"
}
```

Environment variables fill in what the file does not say: `TT_CONNECTOR_RELAY`, `TT_CONNECTOR_STATE` (default `/data` in the image, `~/.tt-connector` otherwise), `TT_CONNECTOR_CONFIG`, `TT_CONNECTOR_ALLOW` (comma separated entries), `TT_CONNECTOR_CONFIRM_ORGANIZATION`, `TT_CONNECTOR_PAIRING_CODE`.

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
dotnet build connector/TetherTrade.Connector.slnx
dotnet test connector/TetherTrade.Connector.slnx
docker build -t tt-connector connector      # Native AOT, in the SDK's AOT image
```

The tests (178) run the real agent against a fake relay and a fake worker (real sessions, real WebSockets, real certificates, real TCP servers on loopback). They also pass on Linux (OpenSSL): `docker run --rm -v ${PWD}/connector:/src -w /src mcr.microsoft.com/dotnet/sdk:11.0-aot dotnet test`.

## Not done

- **The relay is the platform's, not this repository's**: the pairing and session endpoints (`POST /v1/pair`, `wss://.../v1/agent`) are served by TetherTrade's relay. The tests here run the agent against a fake relay and a fake worker.
- **Not tried behind a real network**: a Home Assistant, an Odoo, a Cloudflare tunnel that has to keep a WebSocket open for hours. Throughput numbers (window size, frame size) are the first numbers of the design, to be changed by measurement.
- **Packaging**: no signed releases or SBOM, no Windows installer or service wrapper (it runs as a console program), no Home Assistant add-on, no macOS or 32-bit ARM build. Only `linux-x64` and `linux-arm64` are built, as a container.
- **HTTP/1.1 only** for agent-held credentials (HTTP/2 prior knowledge is not understood and is answered `400`); no per-request credential for raw TCP (SFTP, SMTP): those keep their credentials in the Vault.
- **The configuration changes only the allowlist, limits and audit settings while running**; the relay's address and the state folder need a restart.
- **No self-update**, on purpose: updates are yours (a new image tag).
- **Licence**: [Apache-2.0](LICENSE).
