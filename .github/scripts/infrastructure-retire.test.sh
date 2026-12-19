#!/usr/bin/env bash
# Tests scripts/infrastructure/retire.sh with a mocked az: the retired Python service
# is deleted only after the Bicep apply, only from the fixed name set, apps and jobs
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
  'resource delete') id=${*: -1}; [[ ${id##*/} != "${MOCK_DELETE_FAIL:-}" ]] || exit 1; echo "${id##*/}" >> "$GONE" ;;
  *) exit 99 ;;
esac
MOCK
chmod +x "$tmp/bin/az"
export PATH="$tmp/bin:$PATH" AZURE_SUBSCRIPTION_ID=sub CALLS="$tmp/calls" GONE="$tmp/gone"
run() { : > "$CALLS"; bash "$root/scripts/infrastructure/retire.sh" "$1" > "$tmp/out" 2>&1; }
deletes() { grep '^az resource delete' "$CALLS" | sed 's|.*/||' | paste -sd' ' -; }

expected='["rg-tempo-westeurope-compute/Microsoft.App/containerApps/tempo-westeurope-api","rg-tempo-westeurope-compute/Microsoft.App/containerApps/tempo-westeurope-worker","rg-tempo-westeurope-compute/Microsoft.App/jobs/tempo-westeurope-factory","rg-tempo-westeurope-compute/Microsoft.App/jobs/tempo-westeurope-bootstrap","rg-tempo-westeurope-compute/Microsoft.App/managedEnvironments/tempo-westeurope-environment","rg-tempo-westeurope-data/Microsoft.ContainerRegistry/registries/acrtempoq3daeyp6j7wci"]'
jq -e --argjson e "$expected" '. == $e' "$root/infra/certificates/retire.json" >/dev/null || fail 'retire.json is not exactly the Python service'

# Order comes from the type, not the file: the Python worker first (it races the .NET timers),
# then the other apps and jobs, the environment, then the registry.
jq 'reverse' "$root/infra/certificates/retire.json" > "$tmp/reversed.json"
: > "$GONE"
run "$tmp/reversed.json" || fail "retire failed: $(cat "$tmp/out")"
[[ $(deletes) == 'tempo-westeurope-worker tempo-westeurope-bootstrap tempo-westeurope-factory tempo-westeurope-api tempo-westeurope-environment acrtempoq3daeyp6j7wci' ]] || fail "wrong delete order: $(deletes)"
grep -q -- '--ids /subscriptions/sub/resourceGroups/rg-tempo-westeurope-compute/providers/Microsoft.App/containerApps/tempo-westeurope-api$' "$CALLS" || fail 'delete does not use the full ID in this subscription'

# A failed delete fails the run, and the worker is already gone.
: > "$GONE"
! MOCK_DELETE_FAIL=tempo-westeurope-api run "$root/infra/certificates/retire.json" || fail 'a failed delete passed'
grep -qx tempo-westeurope-worker "$GONE" || fail 'a failed delete left the Python worker running'
: > "$GONE"
run "$root/infra/certificates/retire.json" || fail 'first run failed'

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

# The Bicep apply turns the .NET timers on (the promoted package is already live), so the
# Python service is deleted straight after it, before verify.sh or anything else can fail and
# leave both workers running; a failed apply stops the job before any delete. The preview lists it.
workflow="$root/.github/workflows/infrastructure-deploy.yaml"
apply=$(grep -n -- '--query properties.outputs -o json > build-host/infrastructure/outputs.json' "$workflow" | cut -d: -f1)
verify=$(grep -n 'run: bash scripts/infrastructure/verify.sh build-host/infrastructure/outputs.json' "$workflow" | cut -d: -f1)
retire=$(grep -n 'run: bash scripts/infrastructure/retire.sh infra/certificates/retire.json' "$workflow" | cut -d: -f1)
backend=$(grep -n 'run: bash scripts/infrastructure/deploy-backend.sh' "$workflow" | cut -d: -f1)
[[ -n "$apply" && -n "$retire" && -n "$verify" && -n "$backend" && "$apply" -lt "$retire" && "$retire" -lt "$verify" && "$verify" -lt "$backend" ]] || fail 'retire does not run straight after the Bicep apply, before verify and the package deploy'
! sed -n "$apply,$retire p" "$workflow" | grep -q 'if:\|continue-on-error' || fail 'a condition lets retire run without a successful apply'
grep -q 'Retire (deleted after the Bicep apply succeeds)' "$workflow" || fail 'the preview does not list the retired resources'
echo 'PASS: retire deletes only the Python service, in order, right after the Bicep apply, idempotently, failing closed'
