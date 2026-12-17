#!/usr/bin/env bash
# Tests scripts/infrastructure/deploy-backend.sh (design 6.3) with mocked gh, az
# and curl: the package is verified before any deployment, and the smoke checks
# fail the run. No network, no Azure.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/repo/scripts/infrastructure" "$tmp/bin" "$tmp/release"
cp "$root/scripts/infrastructure/deploy-backend.sh" "$tmp/repo/scripts/infrastructure/"
printf 'api' > "$tmp/release/device-api.zip"
printf 'worker' > "$tmp/release/worker.zip"
(cd "$tmp/release" && sha256sum device-api.zip worker.zip > SHA256SUMS)
good=$(sha256sum "$tmp/release/SHA256SUMS" | cut -d' ' -f1)

cat > "$tmp/bin/gh" <<'MOCK'
#!/usr/bin/env bash
echo "gh $*" >> "$CALLS"
[[ "$1 $2 $3" == "release download backend-package-4242" ]] || exit 90
args="$*"; dir=${args##*--dir }; dir=${dir%% *}
cp "$RELEASE"/* "$dir/"
MOCK
cat > "$tmp/bin/az" <<'MOCK'
#!/usr/bin/env bash
echo "az $*" >> "$CALLS"
[[ "$*" == *'--subscription subscription'* ]] || exit 91
case "$1 $2 $3" in
  'functionapp deployment source') [[ "$*" == *'-g rg-tempo-functions'* ]] || exit 92 ;;
  # Like Azure for a Flex app: the top-level defaultHostName is empty; only the
  # ARM resource carries properties.defaultHostName (seen live on 2026-12-14).
  'functionapp show --subscription') ;;
  'resource show --subscription') [[ "$*" == *'-n func-tempo-api '* && "$*" == *'--resource-type Microsoft.Web/sites '* && "$*" == *'--query properties.defaultHostName '* ]] && echo func-tempo-api.azurewebsites.net ;;
  'functionapp function list')
    if [[ "$*" == *'-n func-tempo-api'* ]]; then printf '%s\n' ${MOCK_API_FUNCTIONS:-func-tempo-api/Device func-tempo-api/Fallback func-tempo-api/Health}
    else printf '%s\n' ${MOCK_WORKER_FUNCTIONS:-func-tempo-worker/DeviceLane func-tempo-worker/DnsLane func-tempo-worker/OperatorCaAccount func-tempo-worker/OperatorFactory func-tempo-worker/OperatorRegistryRestore func-tempo-worker/RegistryBackup}; fi ;;
  *) exit 99 ;;
esac
MOCK
cat > "$tmp/bin/curl" <<'MOCK'
#!/usr/bin/env bash
echo "curl $*" >> "$CALLS"
url=${*: -1}
if [[ "$url" == https://enroll.example.test/health ]]; then
  [[ " $* " != *" -k "* && " $* " != *" --insecure "* ]] || exit 94
  printf "%s" "${MOCK_ENROLL_HEALTH:-$HEALTH_OK}"; exit 0
fi
[[ "$url" == https://func-tempo-api.azurewebsites.net/* ]] || exit 93
if [[ "$url" == */health ]]; then printf "%s" "${MOCK_HEALTH:-$HEALTH_OK}"; exit 0; fi
args="$*"; headers=${args##*-D }; headers=${headers%% *}
body=${args##*-o }; body=${body%% *}
printf "%s" "${MOCK_DEVICE_BODY:-$DEVICE_OK}" > "$body"
printf 'HTTP/2 %s\r\ncontent-type: application/json\r\n%s\r\n' "${MOCK_DEVICE_STATUS:-400}" "${MOCK_DEVICE_CACHE:-cache-control: no-store}" > "$headers"
printf '%s' "${MOCK_DEVICE_STATUS:-400}"
MOCK
chmod +x "$tmp/bin/"*
export PATH="$tmp/bin:$PATH" CALLS="$tmp/calls" RELEASE="$tmp/release" AZURE_SUBSCRIPTION_ID=subscription
export HEALTH_OK='{"status":"ok"}' DEVICE_OK='{"error":"invalid_fields"}'
outputs="$tmp/outputs.json"
write_outputs() {
  jq -n --arg run "${1-4242}" --arg sha "${2-$good}" --arg api "${3-func-tempo-api}" --arg enroll "${4-enroll.example.test}" --arg domain "${5-serve}" \
    '{enrollHostName:{value:$enroll},enrollDomain:{value:$domain},backendBuildRunId:{value:$run},backendPackageSha256:{value:$sha},functionsResourceGroup:{value:"rg-tempo-functions"},deviceApiName:{value:$api},workerAppName:{value:"func-tempo-worker"}}' > "$outputs"
}
run() { (cd "$tmp/repo" && bash scripts/infrastructure/deploy-backend.sh "$outputs"); }
deployed() { cat "$CALLS" 2>/dev/null | grep -c 'deployment source config-zip' || true; }

write_outputs
run > "$tmp/out"
[[ $(deployed) == 2 ]]
grep -q 'config-zip --subscription subscription -g rg-tempo-functions -n func-tempo-api --src build-host/backend-package/device-api.zip' "$CALLS"
grep -q -- '-n func-tempo-worker --src build-host/backend-package/worker.zip' "$CALLS"
grep -q 'Deployed backend package 4242' "$tmp/out"
# Cutover C2: the custom name answers over a chain curl trusts, never with certificate checks off.
grep -q 'curl .*https://enroll.example.test/health' "$CALLS"
if grep -q 'enrollDomain' "$tmp/out"; then echo 'Warned although the certificate is issued' >&2; exit 1; fi
# While issuing, every deployment re-binds without TLS first, so the run says so.
write_outputs 4242 "$good" func-tempo-api enroll.example.test issue
run > "$tmp/out"
grep -q '^::warning::.*enrollDomain' "$tmp/out"
grep -q 'curl .*https://enroll.example.test/health' "$CALLS"
# Off (rollback): the name is not served, so it is not checked.
rm -f "$CALLS"
write_outputs 4242 "$good" func-tempo-api enroll.example.test off
run > "$tmp/out"
if grep -q 'enroll.example.test' "$CALLS"; then echo 'Checked the enroll name while off' >&2; exit 1; fi
write_outputs

rm -f "$CALLS"
write_outputs '' ''
grep -q 'No backend package is promoted' <<< "$(run)"
[[ ! -e "$CALLS" ]] || { echo 'Called out with no package promoted' >&2; exit 1; }

for scenario in bad-run bad-sha bad-name bad-enroll bad-domain sums-mismatch tampered-zip extra-asset health enroll-health device-status device-body device-cache api-has-operator worker-missing-timer; do
  rm -f "$CALLS"
  rm -rf "$tmp/release" && mkdir -p "$tmp/release"
  printf 'api' > "$tmp/release/device-api.zip"
  printf 'worker' > "$tmp/release/worker.zip"
  (cd "$tmp/release" && sha256sum device-api.zip worker.zip > SHA256SUMS)
  write_outputs
  case "$scenario" in
    bad-run) write_outputs '12;id' ;;
    bad-sha) write_outputs 4242 'abc' ;;
    bad-name) write_outputs 4242 "$good" 'func tempo' ;;
    bad-enroll) write_outputs 4242 "$good" func-tempo-api 'enroll.example.test/x' ;;
    bad-domain) write_outputs 4242 "$good" func-tempo-api enroll.example.test on ;;
    sums-mismatch) write_outputs 4242 "$(printf '%064d' 0)" ;;
    tampered-zip) printf 'other' > "$tmp/release/worker.zip" ;;
    extra-asset)
      printf 'x' > "$tmp/release/extra.zip"
      (cd "$tmp/release" && sha256sum device-api.zip extra.zip worker.zip > SHA256SUMS)
      write_outputs 4242 "$(sha256sum "$tmp/release/SHA256SUMS" | cut -d' ' -f1)" ;;
    health) export MOCK_HEALTH='{"status":"down"}' ;;
    enroll-health) export MOCK_ENROLL_HEALTH='{"status":"down"}' ;;
    device-status) export MOCK_DEVICE_STATUS=503 ;;
    device-body) export MOCK_DEVICE_BODY='{"error":"service_unavailable"}' ;;
    device-cache) export MOCK_DEVICE_CACHE='x-other: 1' ;;
    api-has-operator) export MOCK_API_FUNCTIONS='func-tempo-api/Device func-tempo-api/Fallback func-tempo-api/Health func-tempo-api/OperatorFactory' ;;
    worker-missing-timer) export MOCK_WORKER_FUNCTIONS='func-tempo-worker/DnsLane' ;;
  esac
  if run > /dev/null 2>&1; then echo "Unexpected success: $scenario" >&2; exit 1; fi
  case "$scenario" in
    bad-*|sums-mismatch|tampered-zip|extra-asset) [[ $(deployed) == 0 ]] || { echo "Deployed despite: $scenario" >&2; exit 1; } ;;
  esac
  unset MOCK_HEALTH MOCK_ENROLL_HEALTH MOCK_DEVICE_STATUS MOCK_DEVICE_BODY MOCK_DEVICE_CACHE MOCK_API_FUNCTIONS MOCK_WORKER_FUNCTIONS
done
# The apply job deploys the package only after the Bicep deployment and its resource checks.
workflow="$root/.github/workflows/infrastructure-deploy.yaml"
awk '/^  apply:/ { apply=1 } apply && /verify\.sh/ { verify=NR } apply && /deploy-backend\.sh build-host\/infrastructure\/outputs\.json/ { deploy=NR } END { exit !(verify && deploy > verify) }' "$workflow" || { echo 'Workflow does not deploy the package after verify.sh' >&2; exit 1; }
grep -Fq 'GH_TOKEN: ${{ github.token }}' <<< "$(grep -B4 'deploy-backend.sh' "$workflow")" || { echo 'Package download has no token' >&2; exit 1; }
echo 'PASS: promoted package verified before deployment, smoke checks and function lists enforced'
