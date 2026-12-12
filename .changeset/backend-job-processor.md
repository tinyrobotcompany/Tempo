---
"tempo": patch
---

Add the .NET backend's worker job processor, ported from the certificate service's `worker.py`: certificate and address jobs run under a 15-minute lease, clean up an orphaned DNS-01 challenge first, stop invalid persisted jobs before any provider work, persist an issued certificate before cleanup, renew the lease at every checkpoint (so a long order is still saved), and retry failures with the same backoff as Python (600 s, then doubling, at most 6 hours, four attempts). Adds the new issuance cap: at most 4 certificates per device and 40 per fleet (`FLEET_ISSUANCE_LIMIT`, 1 to 45) in any rolling 7 days, charged just before finalize, logging `issuance_budget_reached scope=device|fleet`; the daily `issue_window`/`issue_count` fields stay enforced so a rollback to Python is never less strict. Not yet used at runtime.
