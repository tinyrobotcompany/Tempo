---
"tempo": patch
---
Add `scripts/test-device.mjs`, a throwaway test identity for the live certificate-service smoke test: `create` generates it (keys stay in the git-ignored `build-host/test-device/`) and prints the factory workflow inputs; `status`, `certificate` and `address` send correctly signed requests to `enroll.tempo.tinyrobotcompany.io`. It never touches a real device.
