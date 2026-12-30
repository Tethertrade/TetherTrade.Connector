# Install on Linux

Works on Ubuntu 20.04, Debian 10, RHEL 8 (also Rocky and Alma) and everything newer, and on a Raspberry Pi with the 64-bit system.

1. Open a terminal, or sign in with SSH.
2. Copy the line for your machine, paste it and press Enter.

   A normal PC or server:

   ```bash
   cd ~ && curl -fL https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-linux-x64.tar.gz | tar -xz && sudo ./tt-connector-1.0.0-linux-x64/tt-connector setup
   ```

   A Raspberry Pi or another ARM machine:

   ```bash
   cd ~ && curl -fL https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-linux-arm64.tar.gz | tar -xz && sudo ./tt-connector-1.0.0-linux-arm64/tt-connector setup
   ```

3. Answer the three questions: which system, your pairing code, and whether the name and fingerprint are the same as in the Portal.

Done. It starts by itself with the machine.

## Later

| | |
|---|---|
| **Update** | The same line with the new version. It asks nothing this time. |
| **Another system** | `sudo nano /etc/tt-connector/connector.json`, and add the address between the brackets: `"allow": ["192.168.1.20:8123", "192.168.1.30:443"]`. |
| **Remove** | `sudo ~/tt-connector-1.0.0-linux-x64/tt-connector service uninstall --purge` (ARM: `linux-arm64`). |

Something wrong? [Look here](problems.md).
