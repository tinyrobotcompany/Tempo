---
"tempo": patch
---
Switch the certificate service to production Let's Encrypt, so devices, which trust only the public ISRG roots, accept their certificates. Run **Certificate CA account bootstrap** with `production` before this is deployed; the staging account stays in Key Vault for a rollback. No firmware or API change.
