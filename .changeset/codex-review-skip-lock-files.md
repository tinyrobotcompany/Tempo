---
"tempo": patch
---

The Codex PR review no longer sends generated dependency lock files (`package-lock.json`, `packages.lock.json`, `yarn.lock`, `pnpm-lock.yaml`, `npm-shrinkwrap.json`) to the model, as the engineering standard requires: one lock file can exceed the review limit on its own and cannot be split. Skipped files are listed in the posted review with the size and SHA-256 of their diff; the size limit still applies to everything else, and dependency risk stays covered by the security audit and Dependabot. Ported from Switchboard.
