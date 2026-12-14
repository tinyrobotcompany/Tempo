---
"tempo": patch
---
Fix the backend package deployment stopping at "Invalid device API host name": for a Flex Consumption app, `az functionapp show` leaves the top-level host name empty, so the deploy step now reads it from the app's Azure resource. Both packages already deploy and pass the live checks; the next deployment runs the full smoke check through the pipeline. Devices still use the Container Apps service.
