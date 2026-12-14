# Certificate backend package delivery

The .NET certificate backend ships as one immutable package, with no container
registry (`docs/CERTIFICATE_BACKEND_DOTNET.md` §6.3). The workflow keeps its file and
name, `certificate-image.yaml`, so the history stays. It no longer builds container
images: the Container Apps service keeps the image already selected by `imageDigest`
until it is retired.

## Build (`certificate-image.yaml`, `scripts/certificate-image.sh`)

A main merge touching `backend/**`, `global.json` or the package scripts:

1. runs `scripts/test-backend.sh` and the package script tests;
2. runs `dotnet publish` for `Tempo.Certificates.Api` and `Tempo.Certificates.Worker`
   (Release, `linux-x64`, locked restore, deterministic, `ContinuousIntegrationBuild`);
3. zips each app with fixed timestamps and order (`device-api.zip`, `worker.zip`) and
   writes `SHA256SUMS`;
4. publishes the three files as assets of the GitHub prerelease
   `backend-package-<run id>`. Only this job has `contents: write`. It has no Azure
   access;
5. writes `backendBuildRunId` and `backendPackageSha256` (the SHA-256 of `SHA256SUMS`)
   to the step summary.

Publishing refuses source containing the retired Waveform protocol or configuration,
a run that is not a push to main of this repository, and a publish output without
`host.json` and `functions.metadata`. Building a package does not deploy anything.

## Promotion and deployment (`infrastructure-deploy.yaml`)

A reviewed PR sets `backendBuildRunId` and `backendPackageSha256` in
`infra/certificates/main.bicep`. That merge starts the infrastructure deployment.
After the Bicep deployment and `verify.sh`, `scripts/infrastructure/deploy-backend.sh`:

1. downloads the promoted release's assets;
2. fails unless `SHA256SUMS` hashes to `backendPackageSha256`, lists exactly the two
   zips, and both zips match it. Nothing is deployed otherwise;
3. zip-deploys each Functions app with its own package;
4. checks that each app has exactly its expected functions (no operator route or timer
   on the device API), that `GET /health` returns `{"status":"ok"}`, and that
   `POST /v1/device` with `{}` returns 400 `invalid_fields` with
   `Cache-Control: no-store`. A failed check fails the deployment.

While `main.bicep` promotes no package, the step does nothing. Rollback is a reviewed
PR that sets both values back to the previous promoted package, whose release assets
remain. Never delete a promoted package's release, or the one before it.

No manual dispatch or automatic PR merge is added. Mocked CLI tests
(`.github/scripts/certificate-image.test.sh`, `.github/scripts/deploy-backend.test.sh`)
do not establish a live build or deployment; those remain to be validated live.
