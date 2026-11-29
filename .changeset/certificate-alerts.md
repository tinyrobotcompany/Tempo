---
"tempo": patch
---

Add four Azure Monitor log alert rules for the certificate service, grouped by owner action: worker failing; certificates at risk (within 14 days of expiry, expiry check failed, or Let's Encrypt rate limiting); device requests failing (any invalid job, or three or more failed jobs in an hour); and nonce housekeeping failing or backlogged. Alerts match documented snake_case log-event names in Container Apps console logs, Application Insights traces or Function App logs, so they do not depend on the backend's language or host. They email one recipient from the new required `ALERT_EMAIL` repository secret; infrastructure preview and apply fail until it exists. The expiry and rate-limit events will be emitted by the replacement backend. No device, firmware or API change. Validated with compiled-template alert checks and the full host suite.
