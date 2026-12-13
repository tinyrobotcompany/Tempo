---
"tempo": patch
---

Add the operator caller-token relay to the .NET worker app (design D1) and its first route, `POST /operator/v1/factory`, which replaces the factory registration job. Checks run in order, stopping at the first failure:
1. Only the worker's own host is served. The body is capped at 8 KB, and one request per route may be in flight.
2. A GitHub Actions OIDC approval token must verify against GitHub's published keys, with the right audience, repository, owner, environment (`tempo-factory`) and `refs/heads/main`.
3. The caller's storage token must name the factory identity.
4. Azure must accept that token for one registry read.
5. Only then is the approval consumed: a replay is refused with 409.

The device is then added once, exactly as `manufacturing.py` did (public key only, serial of at most 64 characters). An existing device is never overwritten. Neither token is logged or kept. Steps are audited as `operator_step_completed` and `operator_step_failed`. The app's own identity never gets registry write rights. Not deployed yet; the relay workflow comes in step 12.
