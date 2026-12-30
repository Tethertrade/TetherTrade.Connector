# Install with Docker

Works on every machine with Docker, also a NAS, with an Intel, AMD or 64-bit ARM processor.

1. Put your own address and pairing code in this command, and run it. It is one line.

   ```bash
   docker run -d --name tt-connector --restart unless-stopped -v tt-connector:/data -e TT_CONNECTOR_RELAY=https://connect.tethertrade.io -e TT_CONNECTOR_ALLOW=192.168.1.20:8123 -e TT_CONNECTOR_PAIRING_CODE=<your code> ghcr.io/tethertrade/tt-connector:latest
   ```

2. Run this one, and answer whether the name and fingerprint are the same as in the Portal:

   ```bash
   docker exec -it tt-connector /app/tt-connector confirm
   ```

Done. It starts again by itself with Docker.

## Later

| | |
|---|---|
| **Update** | `docker pull ghcr.io/tethertrade/tt-connector:latest`, then `docker rm -f tt-connector`, then the command of step 1 again without the pairing code. |
| **Another system** | `docker rm -f tt-connector`, then the command of step 1 again without the pairing code and with both addresses: `192.168.1.20:8123,192.168.1.30:443`. |
| **Remove** | `docker rm -f tt-connector`, then `docker volume rm tt-connector`. |

Keep the volume `tt-connector`: without it you have to pair again. To close the container down further, or to use a file for the addresses: [details](../details.md#docker).

Something wrong? [Look here](problems.md).
