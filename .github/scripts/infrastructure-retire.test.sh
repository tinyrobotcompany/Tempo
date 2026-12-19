#!/usr/bin/env bash
# Tests scripts/infrastructure/retire.sh with a mocked az: the retired Python service
# is deleted only after the .NET deploy, only from the fixed name set, apps and jobs
# before their environment, idempotently, and any lookup failure fails the run.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
fail() { echo "FAIL: $*" >&2; exit 1; }
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin"
cat > "$tmp/bin/az" <<'MOCK'
#!/usr/bin/env bash
echo "az $*" >> "$CALLS"
case "$1 $2" in
  'resource list')
    [[ -z "${MOCK_LIST_FAIL:-}" ]] || exit 1
    args=("$@")
    for ((i = 0; i < ${#args[@]}; i++)); do [[ ${args[i]} == --name ]] && name=${args[i + 1]}; done
    if grep -qx "$name" "$GONE"; then echo 0; else echo 1; fi ;;
  'resource delete') id=${*: -1}; echo "${id##*/}" >> "$GONE" ;;
  *) exit 99 ;;
esac
MOCK
chmod +x "$tmp/bin/az"
export PATH="$tmp/bin:$PATH" AZURE_SUBSCRIPTION_ID=sub CALLS="$tmp/calls" GONE="$tmp/gone"
run() { : > "$CALLS"; bash "$root/scripts/infrastructure/retire.sh" "$1" > "$tmp/out" 2>&1; }
deletes() { grep '^az resource delete' "$CALLS" | sed 's|.*/||' | paste -sd' ' -; }

expected='["rg-tempo-westeurope-compute/Microsoft.App/containerApps/tempo-westeurope-api","rg-tempo-westeurope-compute/Microsoft.App/containerApps/tempo-westeurope-worker","rg-tempo-westeurope-compute/Microsoft.App/jobs/tempo-westeurope-factory","rg-tempo-westeurope-compute/Microsoft.App/jobs/tempo-westeurope-bootstrap","rg-tempo-westeurope-compute/Microsoft.App/managedEnvironments/tempo-westeurope-environment","rg-tempo-westeurope-data/Microsoft.ContainerRegistry/registries/acrtempoq3daeyp6j7wci"]'
jq -e --argjson e "$expected" '. == $e' "$root/infra/certificates/retire.json" >/dev/null || fail 'retire.json is not exactly the Python service'

# Order comes from the type, not the file: apps and jobs, then the environment, then the registry.
jq 'reverse' "$root/infra/certificates/retire.json" > "$tmp/reversed.json"
: > "$GONE"
run "$tmp/reversed.json" || fail "retire failed: $(cat "$tmp/out")"
[[ $(deletes) == 'tempo-westeurope-bootstrap tempo-westeurope-factory tempo-westeurope-worker tempo-westeurope-api tempo-westeurope-environment acrtempoq3daeyp6j7wci' ]] || fail "wrong delete order: $(deletes)"
grep -q -- '--ids /subscriptions/sub/resourceGroups/rg-tempo-westeurope-compute/providers/Microsoft.App/containerApps/tempo-westeurope-api$' "$CALLS" || fail 'delete does not use the full ID in this subscription'

# A second run deletes nothing.
run "$root/infra/certificates/retire.json" || fail 'rerun failed'
[[ -z $(deletes) ]] || fail "rerun deleted again: $(deletes)"

# Anything outside the fixed set is refused before any call.
for bad in rg-tempo-westeurope-compute/Microsoft.Web/sites/tempo-westeurope-worker \
  rg-tempo-westeurope-data/Microsoft.Storage/storageAccounts/sttempoq3daeyp6j7wci \
  rg-tempo-westeurope-security/Microsoft.App/containerApps/tempo-westeurope-api \
  'rg-tempo-westeurope-compute/Microsoft.App/containerApps/tempo-westeurope-api/../../sites/x'; do
  jq -n --arg b "$bad" '["rg-tempo-westeurope-compute/Microsoft.App/containerApps/tempo-westeurope-api", $b]' > "$tmp/bad.json"
  : > "$GONE"
  ! run "$tmp/bad.json" || fail "accepted $bad"
  [[ ! -s "$CALLS" ]] || fail "called az before refusing $bad"
done
echo '[]' > "$tmp/empty.json"
! run "$tmp/empty.json" || fail 'accepted an empty list'

# A failed lookup (access, network) fails the run instead of reading as "already gone".
: > "$GONE"
! MOCK_LIST_FAIL=1 run "$root/infra/certificates/retire.json" || fail 'a failed lookup passed'
[[ -z $(deletes) ]] || fail 'deleted after a failed lookup'

# The workflow deletes only after the .NET package deploy succeeded, in the same job,
# and the preview lists what will be deleted for approval.
workflow="$root/.github/workflows/infrastructure-deploy.yaml"
backend=$(grep -n 'run: bash scripts/infrastructure/deploy-backend.sh' "$workflow" | cut -d: -f1)
retire=$(grep -n 'run: bash scripts/infrastructure/retire.sh infra/certificates/retire.json' "$workflow" | cut -d: -f1)
[[ -n "$backend" && -n "$retire" && "$retire" -gt "$backend" ]] || fail 'retire does not run after the backend deploy'
! sed -n "$backend,$retire p" "$workflow" | grep -q 'if:\|continue-on-error' || fail 'a condition lets retire run without a successful deploy'
grep -q 'Retire (deleted after the .NET deploy succeeds)' "$workflow" || fail 'the preview does not list the retired resources'
echo 'PASS: retire deletes only the Python service, in order, after the .NET deploy, idempotently, failing closed'
