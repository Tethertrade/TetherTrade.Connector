# The connector protocol (version 1)

What the agent and the relay say to each other, and what a worker and an agent say to each other **through** the relay. The code is `TetherTrade.Connector.Protocol`; the tests in `tests/TetherTrade.Connector.Tests` are the examples. The design and the reasons are in the platform's `docs/foundations/on-premises.md`.

Two layers, and the relay sees only the first:

```
 worker ══ sealed stream: mutual TLS 1.3, the relay sees ciphertext ══ agent
 worker ── WebSocket ── relay ══ WebSocket, frames, streams, credit ══ agent
```

## The transport

One WebSocket per agent session: `wss://<relay>/v1/agent`, subprotocol `tt-connector.v1`. **Every binary message is one frame**; a text message is a protocol violation and ends the session. The agent dials out and nothing connects to it.

A frame is a 10-byte header and a payload:

| Bytes | Field |
|---|---|
| 0 | type |
| 1 | flags (none are defined; ignore on receipt, send 0) |
| 2–5 | stream id, big endian (0 for session frames) |
| 6–9 | payload length, big endian; **must equal the rest of the message** |

A `DATA`, `WINDOW`, `FIN`, `RST`, `OPEN`, `OPENED`, `REFUSED`, `PING`, `PONG`, `GOAWAY` or `PROOF` payload is at most 32 KiB. `HELLO`, `CHALLENGE` and `WELCOME` are JSON and may be up to 256 KiB (the hello lists the allowlist).

| Type | Value | Direction | Payload |
|---|---|---|---|
| `HELLO` | 1 | agent → relay | JSON: protocols offered, connector id, agent id, version, os, arch, host name, the allowlist (information only), the agent's limits, the fingerprint of the authority it trusts |
| `CHALLENGE` | 2 | relay → agent | JSON: nonce (base64, 32 bytes), relay id, time (Unix ms), the protocol chosen |
| `PROOF` | 3 | agent → relay | 64 bytes: ECDSA P-256 / SHA-256 signature, IEEE P1363 (r ‖ s) |
| `WELCOME` | 4 | relay → agent | JSON: session id, protocol, lowest protocol accepted, initial window, max frame, ping interval, the plan's limits, new authority certificates, an optional message |
| `OPEN` | 5 | relay → agent | JSON: host, port, deadline (ms) |
| `OPENED` | 6 | agent → relay | empty |
| `REFUSED` | 7 | agent → relay | 1 byte reason, then up to 200 bytes of text |
| `DATA` | 8 | both | bytes of the stream |
| `WINDOW` | 9 | both | 4 bytes: credit granted, big endian |
| `FIN` | 10 | both | empty: this side sends no more |
| `RST` | 11 | both | 1 byte reason, then up to 200 bytes of text: the stream is gone |
| `PING` / `PONG` | 12 / 13 | both | `PING` carries 8 bytes (the sender's timestamp); `PONG` returns them |
| `GOAWAY` | 14 | both | 1 byte reason, 4 bytes reconnect-after (ms): no new streams |
| `ROTATE_REQUEST` | 15 | relay → agent | JSON: `requestedAt` (when a person asked the agent to make a new key). Only to an agent that offered `rotate-key` |
| `ROTATE_KEY` | 16 | agent → relay | JSON: `publicKey` (new identity key, DER `SubjectPublicKeyInfo`, base64), `signature` (by the old key) and `proofOfPossession` (by the new key), both base64 ECDSA P-256 / SHA-256, IEEE P1363. Only to a relay that offered `rotate-key` |
| `ROTATE_RESULT` | 17 | relay → agent | 1 byte outcome (`rotated` 0, `refused` 1, `changed` 2, `unavailable` 3), then up to 200 bytes of text |

Refusal reasons: `denied` 1 (not in the allowlist), `unreachable` 2, `dns` 3, `timeout` 4, `busy` 5, `protocol` 6. Reset reasons: `closed` 0, `timeout` 1, `error` 2, `shutdown` 3, `revoked` 4, `protocol` 5. Drain reasons: `drain` 1 (the relay is being deployed: reconnect), `takeover` 2 (the same key connected elsewhere), `revoked` 3 (do not reconnect), `updateRequired` 4, `plan` 5, `protocol` 6, `unknown` 7, `shutdown` 8.

## The handshake

```
agent  → HELLO      {protocols:[1], connectorId, agentId, ...}
relay  → CHALLENGE  {nonce, relayId, time, protocol:1}
agent  → PROOF      sign(ProofData)
relay  → WELCOME    {...}            or   GOAWAY {unknown | revoked | plan | updateRequired}
```

`ProofData` is the concatenation of length-prefixed fields (2-byte big-endian length each): the label `tt-connector-v1`, the connector id, the agent id, the nonce, the relay id; then the protocol (4 bytes) and the time (8 bytes). The relay checks the signature against the identity certificate the Vault holds for **that agent id**. A proof made for another relay, nonce, connector, agent or protocol is of no use, and the relay gives **the same reason** (`unknown`) to an agent it does not know and to a proof that does not verify (it does not say which part was wrong). A proof has 30 seconds.

The agent's identity is a P-256 key pair made on its machine; the private key never leaves it. Only the certificate is sent, at pairing.

## Streams

Only the relay opens streams, with **odd** ids (1, 3, 5, ...). An agent that sends `OPEN` ends the session.

1. `OPEN {host, port, deadlineMs}`. The agent answers `OPENED` or `REFUSED` once. It refuses at once with `busy` when it is draining, has `maxStreams` open, or has used up its opens (`opensPerSecond`, a token bucket), and with `protocol` for a port outside 1–65535 or a host that is empty or longer than 255 bytes. Whether it may reach the target is the agent's **local allowlist** and nothing the platform says.
2. **Credit.** A sender may send only what the receiver granted. Each stream starts with `initialWindow` bytes (from `WELCOME`; 256 KiB) in each direction; the receiver sends `WINDOW` when it has consumed half of it. A receiver that gets more than it granted resets the stream with `protocol`. One slow stream therefore holds back nothing else.
3. `FIN` ends one direction; reads on the other keep working. When both sides have sent `FIN` the stream is forgotten.
4. A side that is **done** sends `FIN` and, if the peer has not finished, `RST (closed)`: what was sent before arrives in order and is read to its end, and both sides free the stream at once. Whatever the peer still sends is dropped and its next write fails.
5. `RST` aborts a stream at once, in either direction.

Per session: `PING` every 25 s; a peer that sent nothing for three intervals is dead and the session ends. A stream idle for 5 minutes or older than 6 hours is reset (`timeout`). `GOAWAY` means no new streams on this session: the open ones run on until they end, and the agent reconnects after the time given. The agent reconnects with a wait that doubles from 1 s to 60 s with full jitter; `revoked` stops it for good.

## Sealed streams

Everything a worker and a system say to each other travels inside a stream **sealed** between the worker and the agent: **TLS 1.3 only, with a certificate on both sides**, run over the stream's bytes. The relay carries ciphertext and has no key, and there is no unsealed mode. The agent is the TLS server.

| | Agent's leaf | Worker's certificate |
|---|---|---|
| Key | ECDSA P-256, new each time | ECDSA P-256, made once per worker process |
| Signed by | the agent's own identity key | the platform's **stream authority** (the Vault) |
| Valid | 48 hours, replaced after 24 | at most 15 minutes (the Vault issues it per call or per few calls) |
| Use | `serverAuth` | `clientAuth` |
| Names (URI SAN) | `urn:tt-connector:{connectorId}:{agentId}` | `urn:tt-connector:{connectorId}` and `urn:tt-organization:{organizationId}` |

- The **worker** trusts exactly one root for a stream: the identity certificate the Vault holds for the agent it expects (so a hostile relay that answers instead of the agent cannot present a certificate), and requires the leaf's name to be that connector and agent.
- The **agent** trusts the authority certificates it received **at pairing**, and requires the worker's certificate to name the connector it belongs to. It reads the organization from the certificate, for its audit log (the organization is never a field of a message).
- Neither side checks revocation (there is no responder to ask); lifetimes are short and a revoked agent is refused by the relay and the Vault.
- **Rotation of the authority.** A new authority certificate is accepted only when an authority the agent already trusts signed it (`CrossSignAuthority`); the relay hands such certificates over in `WELCOME`. A certificate that is not a certificate authority, or that nobody trusted signed, is ignored. The agent forgets authorities that have expired.
- A certificate never outlives the one that signed it (the issuing functions shorten it).
- **TLS 1.3 finishes on the client first.** A worker whose certificate the agent will refuse can see its own handshake succeed: the agent then ends in an error, closes the stream and moves no byte, and the worker's first read is an end or an error. The agent sends `close_notify` before it closes a stream, so a worker reading to the end gets a clean end and not an error.
- On Windows, TLS needs a server certificate whose private key is not ephemeral: the factory exports and reloads every certificate it makes with a key (`Reimport`).

## Agent-held credentials

When an allow entry has `inject`, the stream carries plain **HTTP/1.1** inside the seal (the agent can read it: the seal ends at the agent). The agent reads each request head, drops every header of the configured name and sets its own value, and forwards the body by length or by chunks without reading it; an `Upgrade` request gets the header and then everything after it passes untouched (WebSocket frames are not read). A request outside the entry's `methods` or `paths` is answered `403` and never reaches the system. The agent edits requests, so it reads them **strictly**, and anything a system could read differently from the agent is answered `400` and not forwarded: a bare CR, LF or NUL in a head, a header name that is not a token (a space before the colon), a folded header, both `Content-Length` and `Transfer-Encoding`, a length given twice or not as digits, an encoding other than exactly `chunked`, a version other than HTTP/1.0 and 1.1, and an `Upgrade` to anything but `websocket` (after an upgrade the agent no longer reads the bytes). A `paths` limit compares only **plain** paths: one with a dot segment (`/api/../admin`), a backslash, or an encoded dot, slash, backslash or NUL is refused, and so is an absolute-form target. A head larger than 64 KiB, or a stream that ends inside a head or a body, ends the stream with nothing more forwarded. The value is read (`${file:...}`, `${env:...}`) each time a stream opens, so a rotated secret needs no restart. If the entry says `tls`, the agent speaks TLS to the system itself (optionally pinned by `tlsFingerprint`).

## Pairing

`POST https://<relay>/v1/pair` (JSON), made by the agent on its first start:

```json
{ "code": "ABCD-1234", "identityCertificate": "<base64 DER>", "host": "nas", "version": "1.0.0", "os": "...", "arch": "x64" }
```

```json
{ "connectorId": "...", "agentId": "...", "organizationName": "Acme BV", "authorityCertificates": ["<base64 DER>"] }
```

The code is made in the Portal, valid for one use and 30 minutes, and burnt after five wrong tries. **Trust on first use:** the agent prints the organization's name and the authority's fingerprint (SHA-256, `AA:BB:...`) and connects only after the person who runs it says yes (`tt-connector confirm`, or `confirmOrganization` in the file, which must equal the name). The Portal shows the same fingerprint.

## Key rotation

The agent replaces its identity key over its live session. It is a feature of protocol 1, negotiated: the agent lists `rotate-key` in `HELLO.features`, the relay lists it in `WELCOME.features`, and a frame that belongs to a feature is sent only to a peer that offered it (a peer that does not know a frame type ends the session). A peer that sends no `features` is an older peer and is welcome all the same.

1. **Asked.** A person asks in the Portal, or the agent's own schedule says the key is old (`rotateKeyAfterDays`, 90 by default, 0 turns it off; the age is the identity certificate's start). The relay's part of "asked" is `ROTATE_REQUEST`: a time and nothing else. It carries no key, code or setting; the agent decides, and it may also do it unasked.
2. **Offered.** The agent makes a new P-256 key pair, **writes it to its state folder** (`identity.next.pfx`) and sends `ROTATE_KEY`. Both signatures are over the same data, length-prefixed as in the handshake: the label `tt-connector-rotate-v1`, the connector id, the agent id, **the session id the relay gave in `WELCOME`**, the old public key and the new public key. The old key's signature shows the session's agent made the message; the new key's shows the sender holds the key it offers. A message captured in another session, or for another key, verifies nowhere.
3. **Taken.** The relay checks both signatures against the key the platform holds **now**, has the platform replace the key (it refuses a key that is the old one, not P-256, or another agent's), and answers `ROTATE_RESULT`: `rotated`, or `refused` (nothing changed), `changed` (the platform has another key than the one that signed: nothing changed) or `unavailable` (try again later). A session may offer a few keys, one at a time.
4. **Switched.** On `rotated` the agent renames the new file over the identity, signs the leaves of new streams with the new key and forgets the old private key. Any other answer deletes the new file and keeps the old key; a rotation that was refused is tried again at the next look with a new key.

**The answer can be lost** (the session broke after the platform took the key). The agent then holds a key the platform refuses and a pending key the platform has. At its next connection, a refusal (`GOAWAY unknown`) makes it try the pending key; a welcome with the old key means the platform never took the pending one, and the file is deleted. The leaves of streams that are already open stay valid (at most 48 hours); a worker holds an agent's key for a minute and asks the platform again when a stream cannot be sealed, so the calls right after a rotation work.

## Versions

`HELLO` offers the protocols the agent speaks; the relay picks one and answers with the lowest it still accepts. An agent too old for the relay is told `updateRequired` and the Portal says so; **the relay never sends code or configuration**.
