---
"tempo": patch
---
Fix device address changes, which always failed with `dns_pagination_error`. The worker no longer lists the Spaceship zone, whose name order is not plain character order. It now records the new address, adds its A record, then deletes every other address it may have published, so an interrupted change is cleaned up by the next one. A stored address that is not a LAN address stops the job as `invalid_job`. No action needed; devices whose address change failed can send it again.
