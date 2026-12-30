# Tethertrade Connector

1. In the Tethertrade Portal, open your connector and click **Add an agent**. You get a pairing code.
2. Here, open the **Configuration** tab, fill in the code and click **Save**.
3. On the **Info** tab, click **Start**, and then **Open Web UI**.
4. Compare your company's name and the fingerprint with the Portal. Exactly the same? Click the button.

Done. The Portal shows the connector as online.

In the Portal, the address of Home Assistant is `http://homeassistant:8123`. Do you open Home Assistant without `:8123`? Then it is `http://homeassistant`.

## Later

- **Another system:** add its address and port on the **Configuration** tab, for example `192.168.1.30:443`, and restart the app.
- **Another pairing code** (the connector was removed in the Portal, or belongs to another company): uninstall the app and its data, and install it again.

## Something wrong?

- **The code is not accepted.** A code works once, for 30 minutes. Make a new one in the Portal, fill it in and restart the app.
- **The name or fingerprint is not the same.** Do not click the button, and uninstall the app: somebody else's code was used.
- **Something else.** The **Log** tab says what happens, and which connections were made.
