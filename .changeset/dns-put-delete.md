---
"tempo": patch
---
Fix device address changes, which always failed with `dns_pagination_error`. The worker no longer lists the Spaceship zone, whose name order is not plain character order. It now adds the new A record, then deletes the address it last published. A stored published address that is not a LAN address now stops the job as `invalid_job`. No action needed; devices whose address change failed can send it again.
