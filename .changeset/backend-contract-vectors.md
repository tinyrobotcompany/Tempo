---
"tempo": patch
---

Add the cross-implementation device contract (design 4.3): 81 vectors transcribed from the Python service's `protocol.py`, `service.py` and `app.py`. Each runs through the real .NET device function, endpoint, request handler and Table store on Azurite, and checks the status, exact body, contract headers and stored rows with their table types. The vectors found one difference, now fixed: a wrong method on `/v1/device` or `/health` now answers 405 with `Allow: POST` or `Allow: GET`, as the Python service does.
