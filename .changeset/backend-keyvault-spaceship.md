---
"tempo": patch
---

Add the .NET backend's Key Vault secret reader and Spaceship DNS adapter, ported from the certificate service's `dns.py`. DNS changes stay limited to a device's own name below the device suffix; address changes add before deleting and succeed only once the zone shows exactly the new LAN address; zone lookups binary-search sorted pages and fail for a retry if the zone changes meanwhile; a 401 or 403 drops the cached credentials without replaying the change. Provider replies are never logged. Not yet used at runtime.
