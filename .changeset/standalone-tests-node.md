---
"tempo": patch
---

Seven Python test suites are now `node --test` suites under `.github/scripts/`. They cover branch names, the pre-commit hook, private output files, transport credential and TLS build configuration, the display completion race and the startup contract. Every assertion is kept. The same mutations of their inputs make the old and new suites fail. `scripts/test-transport.sh` and the docs now run the Node versions. No firmware code changes; only the test command in the adapter patch note (`STATION_PATCH.md`) is updated.
