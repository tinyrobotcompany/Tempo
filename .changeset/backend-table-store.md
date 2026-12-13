---
"tempo": patch
---

Add the .NET backend's Azure Tables store, ported from the certificate service's `store.py`: device state rows joined with the read-only device registry, the nonce and row written in one entity-group transaction (a used nonce is `replayed_request`, a stale ETag consumes nothing), bounded nonce sweeps (`nonce_cleanup_budget_reached limit=…`), due-job queries, and the new fleet issuance and expiry-check rows. Integers keep Python's Edm.Int32/Int64 rule, so rows written by either service are read and matched by the other. Tested against the Azurite emulator, a new locked npm dev dependency in `backend/` (never deployed); CI now audits it and fails on high or critical advisories, and Dependabot updates it monthly. Not yet used at runtime.
