---
"tempo": patch
---
Cutover C4: the .NET worker's timers (DNS lane, device lane, registry backup) now run, and the Python Container Apps worker scales to zero, so certificate issuance and address changes are handled by the new backend. Devices still enroll through the Container Apps API until cutover C5b. Rollback: set the timers' `Disabled` settings back to `true` and the Python worker to `minReplicas: 1`. Also documents that the three operator environments need `AZURE_SUBSCRIPTION_ID` and `AZURE_TENANT_ID`.
