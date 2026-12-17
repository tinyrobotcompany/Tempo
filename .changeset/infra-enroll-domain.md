---
"tempo": patch
---
Serve the new .NET device API on `enroll.tempo.tinyrobotcompany.io` with Azure's free managed certificate (cutover C2). Devices and the `enrollmentUrl` output stay on the Container Apps service until cutover C5b. A new `enrollDomain` setting in main.bicep controls the name: `issue` (first deployment), then `serve` (later deployments never take TLS off the name), or `off` to roll back. Each backend deployment now also fails unless the name answers `/health` over a trusted certificate chain. A fresh environment needs the `enroll.tempo` CNAME and `asuid.enroll.tempo` TXT records in Spaceship before its first deployment (docs/FRESH_INFRASTRUCTURE_DELIVERY.md).
