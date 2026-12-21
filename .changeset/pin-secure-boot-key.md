---
"tempo": patch
---
The Secure Boot release key's public half is pinned in `firmware/secure_boot_release_public.pem`, and the OTA release fails if it is signed with any other key. The factory runbook now uses this file as the release key (`RELEASE-public.pem`) for the lockdown, and its commands point at the downloaded flash set.
