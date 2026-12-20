---
"tempo": patch
---
The certificate worker's `device_job_failed` log event now names the failure's exception types (for example `error=TaskCanceledException<-TimeoutException`), never its message, so a failing certificate or DNS job can be diagnosed from the logs. Alerts on the event are unchanged.
