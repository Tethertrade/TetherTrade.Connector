# Changelog

What changed for the person who runs the agent. The versions are those of the image `ghcr.io/tethertrade/tt-connector`, the programs on the [release page](https://github.com/Tethertrade/TetherTrade.Connector/releases) and the package `TetherTrade.Connector.Protocol`: they are released together.

## 1.0.0

The first release.

- The agent dials out to TetherTrade over one connection on port 443, and reaches only what `connector.json` names. No port has to be opened.
- Everything that travels is sealed between TetherTrade's worker and the agent (TLS 1.3 with a certificate on both sides); the relay in between cannot read it.
- An audit log on your own machine of every connection it makes: when, to what, how it ended and how much, never the content.
- A system's token can stay on the agent (`inject`), limited to methods and paths.
- The agent replaces its identity key by itself every 90 days, and when asked in the Portal.
- A container image for Intel/AMD and 64-bit ARM, and programs for Linux and Windows. Each is signed as built from this repository.
