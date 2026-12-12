---
"tempo": patch
---

Add the .NET backend's worker cycle, ported from the certificate service's `runtime.py`: each lane run sweeps expired nonces first (`nonce_cleanup_failed admission=worker` on failure), reads the DNS credentials through the five-minute cache (re-read after a 401/403), and logs `worker_cycle_failed lane=…` instead of stopping the timer. The certificate issuer reads the CA account only when a certificate job needs it, uses one account URI per CA (`acme-account-uri-staging` / `-production`, falling back to the legacy `acme-account-uri` only for the CA it belongs to), drops a rejected account from the cache, and logs `ca_rate_limited`. It checks account URIs against Let's Encrypt's real `/acme/acct/` path; the Python check expected `/acct/` and would have refused every real account. The device lane also runs the hourly expiry check, logging `certificate_expiring_soon count=…` or `certificate_expiry_check_failed`. Not yet used at runtime.
