# Changelog

What changed for the person who runs the agent. The versions are those of the image `ghcr.io/tethertrade/tt-connector`, the programs on the [release page](https://github.com/Tethertrade/TetherTrade.Connector/releases) and the package `TetherTrade.Connector.Protocol`: they are released together.

## 1.0.0

The first release.

- The agent dials out to Tethertrade over one connection on port 443, and reaches only what `connector.json` names. No port has to be opened.
- Everything that travels is sealed between Tethertrade's worker and the agent (TLS 1.3 with a certificate on both sides); the relay in between cannot read it.
- An audit log on your own machine of every connection it makes: when, to what, how it ended and how much, never the content.
- A system's token can stay on the agent (`inject`), limited to methods and paths.
- The agent replaces its identity key by itself every 90 days, and when asked in the Portal.
- A container image, and programs for Linux, macOS and Windows, each for Intel/AMD and 64-bit ARM. Every file is built from this repository on GitHub, with a signed proof of that.
- `tt-connector setup` asks three questions, and then it is installed, paired and running. On Windows a double click on the program does the same.
- It runs on Windows 10, Windows Server 2016 and Linux systems from 2019 on, and everything newer.
- `tt-connector service install` keeps it running as a service of Linux (systemd), macOS (launchd) or Windows, under an account of its own; again with a newer version it is the update, and `service uninstall` removes it.
- An app for Home Assistant: add it with one click, fill in the pairing code and say yes on its page. No terminal.
- A manifest for Kubernetes.
- Until somebody confirms the organization, the agent waits and connects to nothing.
