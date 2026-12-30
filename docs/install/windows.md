# Install on Windows

Works on Windows 10 and 11, and on Windows Server 2016 and newer. You need an administrator of the PC.

1. Download [the program](https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-win-x64.zip). (Only for a PC with an ARM processor: [this one](https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-win-arm64.zip).)
2. Right-click the downloaded file and choose **Extract All**.
3. Open the new folder and double-click **tt-connector**.
   - Does Windows say it protected your PC? Click **More info**, then **Run anyway**.
   - Does Windows ask for permission? Click **Yes**.
4. Answer the three questions: which system, your pairing code, and whether the name and fingerprint are the same as in the Portal.

Done. It starts by itself with Windows, also when nobody is signed in.

## Later

| | |
|---|---|
| **Update** | Download the new version and do the same steps. It asks nothing this time. |
| **Another system** | Open Notepad as administrator, then the file `C:\ProgramData\Tethertrade Connector\connector.json`. Add the address between the brackets: `"allow": ["192.168.1.20:8123", "192.168.1.30:443"]`. |
| **Remove** | Open PowerShell as administrator in the folder of step 3 and type `.\tt-connector.exe service uninstall --purge`. |

Something wrong? [Look here](problems.md).
