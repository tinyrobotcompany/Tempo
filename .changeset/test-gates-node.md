---
"tempo": patch
---

Host-test dependency preparation and the firmware and browser coverage gates now run on Node.js instead of Python (`scripts/prepare-tests.mjs`, `scripts/check-coverage.mjs`, `scripts/check-browser-coverage.mjs`). The pinned dependency URLs and SHA-256 checksums, the 80% per-file floors, the files they cover and the reports they write are unchanged; ZIP extraction still rejects tampered archives, unexpected layouts and path traversal, and now also rejects encrypted, ZIP64 and CRC-mismatched archives. Developers need no action beyond Node 22, which the test suite already required. No firmware or device behaviour changes.
