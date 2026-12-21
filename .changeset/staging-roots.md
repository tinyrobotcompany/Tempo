---
"tempo": patch
---
The certificate worker now trusts the four published Let's Encrypt staging roots built into it, instead of reading an `acme-staging-roots` secret that nothing ever wrote. Every staging certificate job had failed with `SecretNotFoundException` since cutover C4. `device_job_failed` also shows the failure's code when it is one of the service's fixed snake_case codes (for example `InvalidOperationException:dns_provider_error`), so the failing DNS jobs can be diagnosed. No action needed.
