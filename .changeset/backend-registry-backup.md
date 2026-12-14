---
"tempo": patch
---

Add the DeviceRegistry backup and restore to the .NET worker (design 9). This replaces PR #56's Python job, which was never merged.

- **Backup:** a daily `RegistryBackup` timer at 03:17 UTC exports the registry with its own `backup` identity, which can only read the registry and add blobs. The blob is `device-registry/YYYY/MM/DD/<UTC stamp>.json` in the `device-registry-backups` container, written once, never replaced. The format is #56's `tempo-device-registry-v1`, with Int64 values kept typed. The timer logs `registry_backup_completed entities=N` or `registry_backup_failed`.
- **Restore:** the operator route `POST /operator/v1/registry-restore` uses the restore identity's storage token and needs a single-use approval from the `tempo-restore` environment.
  - Without a backup name, it lists the ten newest backups.
  - With a name, it validates every row against its public key and rejects the whole backup if one row does not match. It then compares the backup with the live registry.
  - With `apply: true`, it only adds missing rows: it never updates a row, and `DeviceState` is untouched.

New app settings: `BACKUP_BLOB_ENDPOINT`, `BACKUP_CLIENT_ID`, `RESTORE_PRINCIPAL_ID`. A missing or invalid backup setting never stops the worker: each daily run then logs `registry_backup_failed`, and the restore route is not served. Not deployed yet.
