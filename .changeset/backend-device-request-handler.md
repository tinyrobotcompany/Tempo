---
"tempo": patch
---

Add the .NET backend's device request handler, ported from the certificate service's `service.py`: it authenticates each signed device request, sweeps that device's expired nonces (at most 32, failing closed and logging `nonce_cleanup_failed admission=denied`), applies the 30-a-minute request limit, and records at most one certificate or address job per lane together with the request's nonce, retrying lost races up to four times. Also adds the worker's five-minute secret cache (`secret_cache.py`), now allowing the per-CA `acme-account-uri-staging` and `acme-account-uri-production` names. Not yet used at runtime.
