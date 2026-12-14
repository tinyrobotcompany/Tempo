---
"tempo": patch
---
Fix the .NET backend deployment failing at "Failed to fetch host key": the Functions host keeps its keys under the app's lowercase site name (`azure-webjobs-secrets/<site>/`), but each app's host-storage access condition allowed only its host-ID folders, so the host could neither read nor create its keys. Each app may now also use its own site-name folder; it still cannot touch the other app's folders. The same change promotes backend package 49296093152 (built from a95ad4e, with the `/health` routing fix) to both apps. Devices still use the Container Apps service; nothing changes for them.
