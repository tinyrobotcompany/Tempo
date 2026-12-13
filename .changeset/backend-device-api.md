---
"tempo": patch
---

Add the .NET `device-api` Azure Functions app (isolated worker, ASP.NET Core integration), ported byte for byte from the certificate service's `app.py`. Checks run in the same order as before: admission (429 `slow_down`), then exactly `application/json` (415), then a streamed body cap of 6,144 bytes (413), then the device handler. Rejections keep their code and status with `Cache-Control: no-store` and `Retry-After: 30`. Any other failure is a detail-free 503 with `Retry-After: 60`. Replies keep Python's JSON key order and escaping. It also serves `GET /health`, plus 404 and 405 for any other route or method. The app holds Table access only, through its managed identity, and fails at start-up if a setting is missing or unsafe. Not deployed yet.
