---
"tempo": patch
---

Add the .NET 10 backend skeleton for the certificate service replacement (design in `docs/CERTIFICATE_BACKEND_DOTNET.md`): a clean-architecture solution under `backend/` (Domain, Application, Infrastructure, each with architecture tests that enforce inward-only dependencies), centrally pinned and lock-file-restored packages, and `scripts/test-backend.sh`, which runs every test project, fails if any project runs zero tests, enforces layered line and branch coverage floors with a new Node checker (`.github/scripts/check-backend-coverage.mjs`, with tests), and audits NuGet packages for vulnerabilities. The pre-commit suite and the existing required Certificate Service Tests job now run it. No service behaviour changes yet; the Python service still runs.
