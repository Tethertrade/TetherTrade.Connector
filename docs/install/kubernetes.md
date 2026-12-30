# Install in Kubernetes

1. Download the manifest and put the address of your own system in its `allow`:

   ```bash
   curl -fLO https://github.com/Tethertrade/TetherTrade.Connector/releases/download/v1.0.0/tt-connector-1.0.0-kubernetes.yaml
   ```

2. Install it:

   ```bash
   kubectl apply -f tt-connector-1.0.0-kubernetes.yaml
   kubectl -n tt-connector rollout status deploy/tt-connector
   ```

3. Pair it, and answer whether the name and fingerprint are the same as in the Portal:

   ```bash
   kubectl -n tt-connector exec deploy/tt-connector -- /app/tt-connector pair <your code>
   kubectl -n tt-connector exec -it deploy/tt-connector -- /app/tt-connector confirm
   ```

## Later

| | |
|---|---|
| **Update** | `kubectl -n tt-connector set image deploy/tt-connector tt-connector=ghcr.io/tethertrade/tt-connector:1.1.0` |
| **Another system** | `kubectl -n tt-connector edit configmap tt-connector`. It is used within two minutes, without a restart. |
| **Remove** | `kubectl delete namespace tt-connector` |

What it makes in your cluster, and how to install it from a pipeline: [details](../details.md#kubernetes). Something wrong? [Look here](problems.md).
