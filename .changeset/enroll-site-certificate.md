---
"tempo": patch
---
Fix the enroll name's managed certificate on the Flex device API: Azure requires a site-scoped certificate (`Microsoft.Web/sites/certificates`) there and refused the resource-group certificate, which failed the C2 deployment before TLS was enabled. Nothing used the name yet; devices still use the Container Apps service.
