---
"tempo": patch
---
Promote the first .NET backend package (build run 49246505145, built from commit 03c3ebc) to the Flex Consumption device API and worker apps. On merge, the infrastructure deployment downloads the package, checks both zips against the pinned checksum, deploys them, and requires the exact function list and a passing health and request check on the device API. The worker's timers stay disabled and the Container Apps service keeps serving devices; nothing changes for devices yet.
