# Build it yourself

## Build and test

```powershell
dotnet build TetherTrade.Connector.slnx
dotnet test TetherTrade.Connector.slnx
docker build -t tt-connector .      # Native AOT, in the SDK's AOT image
```

The tests run the real agent against a fake relay and a fake worker (real sessions, real WebSockets, real certificates, real TCP servers on loopback). They also run on Linux: `docker run --rm -v ${PWD}:/src -w /src mcr.microsoft.com/dotnet/sdk:11.0-aot dotnet test`.

`InstalledAgentTests` does what a customer does with the finished program: install, pair, confirm, use, change, restart, update, remove. It changes the machine, so it runs only when it is told to; CI does it as a service on Linux, macOS and Windows, with the image in Docker and in Kubernetes (`tools/try-image.sh`), and on older Linux systems (`tools/try-old-linux.sh`).

The program for Linux is built on an old Linux (`tools/linux.Dockerfile`), so that it also runs on one.

## Release

A version is published by pushing its tag (`v1.2.3`; `v1.2.3-rc.1` for a trial, which does not become `latest`) on a commit of `master`, after its text is in [CHANGELOG.md](../CHANGELOG.md). [release.yml](../.github/workflows/release.yml) builds and tests everything first and then waits for an approval in the environment `release`; after it the image, the programs and the protocol library on nuget.org are published. No key is stored for any of it: nuget.org trusts this workflow through a [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) policy (owner `Tethertrade`, repository `TetherTrade.Connector`, workflow file `release.yml`, environment `release`), and the environment's variable `NUGET_USER` is the nuget.org profile name of whoever made that policy.
