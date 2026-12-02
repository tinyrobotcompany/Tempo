---
"tempo": patch
---

CI helper scripts now run on Node.js 22 instead of Python. Firmware change detection and the "CI Required" gate (`.github/scripts/firmware-changes.mjs`) and the pinned-action-only check used by the changeset check (`.github/scripts/action-version-only.mjs`) replace their Python versions with the same decisions and exit codes; differential runs against the old scripts matched on every case. The changeset check reads the release version with awk, and "Security Audit Required" evaluates job results with jq. Their Python tests are now `node --test` suites with every original assertion kept. No firmware or device behaviour changes.
