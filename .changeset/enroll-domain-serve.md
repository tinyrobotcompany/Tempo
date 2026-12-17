---
"tempo": patch
---
The `enroll.tempo.tinyrobotcompany.io` certificate exists (issued 2026-12-17 by DigiCert, valid to 2027-06-17, auto-renewed), so `enrollDomain` is now `serve`: infrastructure deployments only re-apply its TLS binding and never serve the name without TLS. Devices still use the Container Apps service until cutover C5b.
