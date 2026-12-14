---
"tempo": patch
---
The certificate backend now ships as one immutable package instead of a container image. A main merge touching `backend/**` builds `device-api.zip`, `worker.zip` and `SHA256SUMS` with locked restore, and publishes them as the `backend-package-<run id>` GitHub prerelease, with no Azure access. A reviewed PR promotes a package by setting `backendBuildRunId` and `backendPackageSha256` in `main.bicep`. The infrastructure deployment then verifies the package against that hash, zip-deploys each Functions app, and smoke-tests the function lists, `/health` and `/v1/device`. Until a package is promoted, the deployment step does nothing. No new Container Apps images are built.
