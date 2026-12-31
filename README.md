# Tethertrade Connector

A small program that lets Tethertrade reach a system in **your own network**, such as Home Assistant, Odoo, Business Central or a file server.

- It only reaches the systems **you** name.
- You do not have to open a port or change your firewall.
- Nobody in between can read what is sent.

## Install

You need one machine in your network that is always on. It does not have to be the machine Tethertrade must reach.

First get a **pairing code**: in the Tethertrade Portal, open your connector and press **Add an agent**. Then choose your machine:

| | |
|---|---|
| **[Home Assistant](docs/install/home-assistant.md)** | Home Assistant OS, without a terminal |
| **[Windows](docs/install/windows.md)** | Windows 10 and 11, Windows Server 2016 and newer |
| **[Mac](docs/install/mac.md)** | macOS 14 and newer |
| **[Linux](docs/install/linux.md)** | Ubuntu, Debian, RHEL, Raspberry Pi |
| **[Docker](docs/install/docker.md)** | Any machine with Docker, also a NAS |
| **[Kubernetes](docs/install/kubernetes.md)** | A cluster |

Not sure? Take the one of the machine you have. You do not need Docker.

Something wrong? See [When it does not work](docs/install/problems.md).

## More

- [Details](docs/details.md): every setting, the audit log, how to check a download, what is secured and how
- [Protocol](docs/protocol.md): how the connector and Tethertrade talk
- [Build it yourself](docs/build.md), and how a version is released
- [What changed](CHANGELOG.md)

Licence: [Apache-2.0](LICENSE).
