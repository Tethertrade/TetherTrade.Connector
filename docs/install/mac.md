# Install on a Mac

Works on macOS 14 and newer. You need the password of an administrator of the Mac.

1. Open **Terminal** (press Command and Space, type `terminal`, press Enter).
2. Copy the line for your Mac, paste it and press Enter. Not sure which? Apple menu, **About This Mac**: it says M1 or higher, or Intel.

   Apple M1 or newer:

   ```bash
   cd ~ && curl -fL https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-osx-arm64.tar.gz | tar -xz && sudo ./tt-connector-1.0.0-osx-arm64/tt-connector setup
   ```

   Intel:

   ```bash
   cd ~ && curl -fL https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-osx-x64.tar.gz | tar -xz && sudo ./tt-connector-1.0.0-osx-x64/tt-connector setup
   ```

3. Type your password. You do not see it while you type.
4. Answer the three questions: which system, your pairing code, and whether the name and fingerprint are the same as in the Portal.

Done. It starts by itself with the Mac, also when nobody is signed in. Set the Mac so that it does not go to sleep.

## Later

| | |
|---|---|
| **Update** | The same line with the new version. It asks nothing this time. |
| **Another system** | `sudo nano /etc/tt-connector/connector.json`, and add the address between the brackets: `"allow": ["192.168.1.20:8123", "192.168.1.30:443"]`. |
| **Remove** | `sudo ~/tt-connector-1.0.0-osx-arm64/tt-connector service uninstall --purge` (Intel: `osx-x64`). |

Something wrong? [Look here](problems.md).
