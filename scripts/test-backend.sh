#!/usr/bin/env bash
# .NET backend validation, shared by the pre-commit hook (via test-all.sh) and CI.
# Locked restore, every test project (zero tests fail), layered coverage floors,
# and a vulnerable-package audit. A missing SDK fails; it is never skipped.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
command -v dotnet >/dev/null || { echo 'Backend tests require the .NET SDK named in global.json.' >&2; exit 1; }
command -v node >/dev/null || { echo 'Backend coverage check requires Node.js 22.' >&2; exit 1; }
# Fails if no installed SDK satisfies global.json.
dotnet --version >/dev/null
solution=backend/Tempo.Certificates.sln
results="$root/build-host/backend-test"
rm -rf "$results"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# Azurite (Table emulator for the store tests) from the locked dev dependency;
# reinstalled only when the lock file changes.
stamp=backend/node_modules/.tempo-lock-sha256
lock_sha="$(node -e "process.stdout.write(require('crypto').createHash('sha256').update(require('fs').readFileSync('backend/package-lock.json')).digest('hex'))")"
if [[ ! -f "$stamp" || "$(cat "$stamp")" != "$lock_sha" ]]; then
  npm ci --prefix backend --ignore-scripts --no-audit --no-fund
  printf '%s' "$lock_sha" > "$stamp"
fi
dotnet restore "$solution" --locked-mode
dotnet build "$solution" -c Release --no-restore
# One results directory per test project: a shared coverage file name would let
# concurrently running projects overwrite each other's coverage.
projects=()
for project in backend/tests/*/*.Tests.csproj; do
  name="$(basename "$project" .csproj)"
  projects+=("$name")
  dotnet test --project "$project" -c Release --no-build --results-directory "$results/$name" \
    --coverage --coverage-output-format cobertura --coverage-output coverage.cobertura.xml --report-trx
done
[[ ${#projects[@]} -gt 0 ]] || { echo 'No backend test projects found.' >&2; exit 1; }
node .github/scripts/check-backend-coverage.mjs "$results" backend/coverage-thresholds.json "${projects[@]}"
audit="$results/vulnerable.txt"
dotnet list "$solution" package --vulnerable --include-transitive > "$audit"
if grep -q 'has the following vulnerable packages' "$audit"; then
  cat "$audit" >&2
  echo 'Vulnerable NuGet packages found.' >&2
  exit 1
fi
echo 'Backend tests, coverage floors and package audit passed.'
