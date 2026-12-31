# When it does not work

| What you see | What to do |
|---|---|
| The code is not accepted | A code works once, for 30 minutes. Make a new one in the Portal and try again. |
| It asks for an administrator | Windows: right-click PowerShell, **Run as administrator**. Mac and Linux: put `sudo` in front of the command. |
| The name or fingerprint is not the same as in the Portal | Type `no` (Home Assistant: do not click the button), and remove the connector. Somebody else's code was used. |
| Windows does not start the program at all | *Smart App Control* is on. Use another PC or Docker. |
| The Portal says the connector is offline | Is the machine on? May it reach `https://connect.tethertrade.io` (port 443)? Then read the messages, below. |
| Online, but the system is not reached | Is the address and port right in `connector.json` (Home Assistant: on the **Configuration** tab)? Can this machine open that address itself? |

**Where the messages are**

| | |
|---|---|
| Home Assistant | The **Log** tab of the app |
| Windows | `C:\ProgramData\Tethertrade Connector\agent.log` (open Notepad as administrator) |
| Mac | `sudo cat /var/db/tt-connector/agent.log` |
| Linux | `sudo journalctl -u tt-connector` |
| Docker | `docker logs tt-connector` |
| Kubernetes | `kubectl -n tt-connector logs deploy/tt-connector` |

Next to `agent.log` (Linux: in `/var/lib/tt-connector`, Docker: in `/data`; Home Assistant: in the same log) is `audit.log`: every connection it made, and [how it ended](../details.md#the-audit-log).

**It cannot be installed on my old PC.** It does not have to be on the machine Tethertrade must reach. Any other PC in the same network that is always on will do.
