---
"tempo": patch
---

Repository tooling: the OTA release planner/packager (`scripts/ota-release.mjs`) and its tests are now Node.js 22 (`node --test`), replacing `scripts/ota-release.py`, `tests/test_ota_release.py`, `tests/test_ota_publication.py` and `tests/test_idf_security.py`. Behaviour is unchanged: the same version allocation, release notes, manifest bytes, refusals and draft-asset verification. A side-by-side run of both versions on identical inputs matched in every case. No firmware change.
