---
"tempo": patch
---

Firmware build checks now run on Node.js instead of Python. The ESP-IDF security preflight (`node scripts/check-idf-security.mjs "$IDF_PATH"`) and the PSRAM placement check for transport snapshots (`node scripts/check-transport-memory.mjs`) run with plain `node` in CI, the OTA release build, `scripts/idf.sh` and `scripts/secure-build.mjs`, so they no longer depend on the ESP-IDF Python. The real identity installer test (`scripts/test-identity-real.sh`) builds its ephemeral OpenSSL fixtures with `tests/identity-chain-fixtures.mjs`. The unused phone HTTPS, PRIM API and PRIM TLS probe scripts and their test fixture are removed. Same checks, PASS messages and pass/fail exit codes; no firmware or device behaviour changes.
