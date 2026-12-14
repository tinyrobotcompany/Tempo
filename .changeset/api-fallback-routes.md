---
"tempo": patch
---
Fix `/health` on the new .NET device API returning 404: the Functions host matched the catch-all route before the literal one. The catch-all now serves the two contract paths (`/health` and `/v1/device`) exactly as their own routes do, matched case-sensitively like the Python service, so every request gets the contract response whichever route the host picks. Devices still use the Container Apps service; nothing changes for them.
