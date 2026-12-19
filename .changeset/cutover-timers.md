---
"tempo": patch
---
Cutover C4a: the .NET worker's timers (DNS lane, device lane, registry backup) now run, beside the Python Container Apps worker, which keeps running until step C4b scales it to zero once the .NET worker is seen processing jobs. Running both is safe (leases, ETags, `next_attempt`), and a failed .NET deployment can no longer leave no worker. The daily registry backup failure now raises the housekeeping alert. Devices still enroll through the Container Apps API until cutover C5b. Rollback: set the timers' `Disabled` settings back to `true`. Also documents that the three operator environments need `AZURE_SUBSCRIPTION_ID` and `AZURE_TENANT_ID`.
