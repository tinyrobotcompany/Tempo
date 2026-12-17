---
"tempo": patch
---
Serve the new .NET device API on `enroll.tempo.tinyrobotcompany.io` with Azure's free managed certificate (cutover C2). The `enrollmentUrl` deployment output now gives this name, which the production firmware will use from cutover C5b; devices still use the Container Apps service until then. Each backend deployment now also fails unless the name answers `/health` over a trusted certificate chain. A fresh environment needs the `enroll.tempo` CNAME and `asuid.enroll.tempo` TXT records in Spaceship before its first deployment (docs/FRESH_INFRASTRUCTURE_DELIVERY.md).
