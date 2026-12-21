---
"tempo": patch
---
The Python certificate service is no longer tested or audited: its tests, lock files, `scripts/test-certificates.sh`, the CI test and pip-audit step, and its Dependabot entries are deleted. The .NET backend replaced it at cutover C4, and the service code itself is deleted in the next PR. Developers no longer need the service's Python packages to run the full test suite.
