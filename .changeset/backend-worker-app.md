---
"tempo": patch
---

Add the .NET `worker` Azure Functions app, replacing the Python worker's two loops with two timers: `DnsLane` every 30 s and `DeviceLane` every 60 s. Each runs the nonce sweep and that lane's due jobs; `DeviceLane` also runs the hourly certificate expiry check. Being separate functions, a long certificate order never delays an address change. The app reads Tables, Key Vault (through the 300 s secret cache), Spaceship and Let's Encrypt with its managed identity. It checks every setting at start-up: Azure HTTPS endpoints only, `ACME_ENVIRONMENT` staging or production, a device suffix below the DNS domain, and `FLEET_ISSUANCE_LIMIT` 1 to 45 (default 40). Not deployed yet.
