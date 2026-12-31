# Install in Home Assistant

Works on Home Assistant OS, for example Home Assistant Green or a Raspberry Pi. You need an administrator of Home Assistant. (No **Apps** in the settings? Then take [Docker](docker.md).)

1. Click this button, then **Add**, and then **Install**.

   [![Open the app in Home Assistant](https://my.home-assistant.io/badges/supervisor_app.svg)](https://my.home-assistant.io/redirect/supervisor_app/?app=b8b3475e_tethertrade_connector&repository_url=https%3A%2F%2Fgithub.com%2FTethertrade%2FTetherTrade.Connector)

2. Open the **Configuration** tab, fill in your pairing code and click **Save**.
3. Go back to the **Info** tab and click **Start**, and then **Open Web UI**.
4. Are the name and fingerprint the same as in the Portal? Click **Yes, exactly the same**.

Done. It starts by itself with Home Assistant.

In the Portal, the address of Home Assistant is `http://homeassistant:8123`. Do you open Home Assistant without `:8123`? Then it is `http://homeassistant`.

## Later

| | |
|---|---|
| **Update** | Home Assistant tells you, like every other update. |
| **Another system** | Add its address on the **Configuration** tab, for example `192.168.1.30:443`, and restart the app. |
| **Remove** | Click **Uninstall** on the **Info** tab, and remove its data too. |

Something wrong? [Look here](problems.md).
