---
"tempo": patch
---

Pull requests now show six checks instead of nineteen: `PR Rules`, `Unit Tests`, `Security`, `Codex Review`, `Required`, and `ESP32-P4 Build` / `Infrastructure` when firmware or infrastructure inputs change. Every test and scan that ran before still runs:
- `PR Rules` combines the branch name, PR title, changeset and change detection.
- `Unit Tests` runs the commit hook's full suite, which includes the certificate service and .NET backend, plus the locked dependency audit.
- `Security` runs Gitleaks, the dependency audit and CodeQL for all four languages, with the same per-language categories and high-severity gate.
- `Required` replaces `CI Required` and `Security Audit Required`. It fails unless every selected job succeeded.

`.github/required-checks.json` is now `Required` and `Codex Review`. `Ensure Required Checks` applies the list exactly, so retired check names stop being required. No firmware behaviour changes.
