#!/usr/bin/env bash
# Tests scripts/infrastructure/operator-relay.sh (design 1.4) with mocked az, git
# and curl: run context, host confirmation before any token exists, tokens never
# in arguments or output, private token files always removed, failures fail.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/repo/scripts/infrastructure" "$tmp/bin"
cp "$root/scripts/infrastructure/operator-relay.sh" "$tmp/repo/scripts/infrastructure/"
data_token=DATA-PLANE-TOKEN-$RANDOM$RANDOM
approval_token=APPROVAL-TOKEN-$RANDOM$RANDOM
request_token=REQUEST-TOKEN-$RANDOM$RANDOM
cat > "$tmp/bin/git" <<'MOCK'
#!/usr/bin/env bash
printf '%s\trefs/heads/main\n' "${MOCK_HEAD:-$GITHUB_SHA}"
MOCK
cat > "$tmp/bin/az" <<'MOCK'
#!/usr/bin/env bash
echo "az $*" >> "$CALLS"
case "$*" in
  'account show --query id -o tsv') echo "${MOCK_SUBSCRIPTION:-subscription}" ;;
  'account show --query tenantId -o tsv') echo tenant ;;
  'resource show --ids /subscriptions/subscription/resourceGroups/rg-tempo-westeurope-compute/providers/Microsoft.Web/sites/tempo-westeurope-worker --query properties.defaultHostName -o tsv')
    echo "${MOCK_HOST-tempo-westeurope-worker.azurewebsites.net}" ;;
  "account get-access-token --resource $EXPECTED_RESOURCE --query accessToken -o tsv") echo "$DATA_TOKEN" ;;
  *) exit 99 ;;
esac
MOCK
cat > "$tmp/bin/curl" <<'MOCK'
#!/usr/bin/env bash
echo "curl $*" >> "$CALLS"
args=("$@")
headers=()
for ((i = 0; i < ${#args[@]}; i++)); do
  case "${args[i]}" in
    -H) headers+=("${args[i + 1]}") ;;
    -o) out=${args[i + 1]} ;;
    --data-binary) body=${args[i + 1]#@} ;;
  esac
done
url=${args[${#args[@]}-1]}
header_text() { for h in "${headers[@]}"; do if [[ "$h" == @* ]]; then cat "${h#@}"; echo; else echo "$h"; fi; done; }
# Every header file a request reads is private to this run.
for h in "${headers[@]}"; do [[ "$h" != @* ]] || [[ $(stat -c %a "${h#@}" 2>/dev/null || stat -f %Lp "${h#@}") == 600 ]] || exit 95; done
if [[ "$url" == "$ACTIONS_ID_TOKEN_REQUEST_URL&audience=tempo-operator-$EXPECTED_STEP" ]]; then
  header_text | grep -qx "Authorization: bearer $REQUEST_TOKEN" || exit 96
  printf '{"value":"%s"}' "$APPROVAL_TOKEN" > "$out"
  exit 0
fi
[[ "$url" == "https://tempo-westeurope-worker.azurewebsites.net/operator/v1/$EXPECTED_STEP" ]] || exit 97
header_text | grep -qx "Authorization: Bearer $DATA_TOKEN" || exit 98
header_text | grep -qx "X-Tempo-Approval: $APPROVAL_TOKEN" || exit 98
cp "$body" "$SENT_BODY"
printf '%s' "${MOCK_RESPONSE:-{\"ok\":true\}}" | sed 's/\\}/}/' > "$out"
printf '%s' "${MOCK_STATUS:-200}"
MOCK
chmod +x "$tmp/bin/"*
export PATH="$tmp/bin:$PATH" CALLS="$tmp/calls" SENT_BODY="$tmp/sent" DATA_TOKEN=$data_token APPROVAL_TOKEN=$approval_token REQUEST_TOKEN=$request_token
export EXPECTED_STEP=factory EXPECTED_RESOURCE=https://storage.azure.com
export GITHUB_ACTIONS=true GITHUB_EVENT_NAME=workflow_dispatch GITHUB_REF=refs/heads/main GITHUB_REPOSITORY=tinyrobotcompany/Tempo
export GITHUB_SHA=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa AZURE_SUBSCRIPTION_ID=subscription AZURE_TENANT_ID=tenant
export ACTIONS_ID_TOKEN_REQUEST_URL='https://token.actions.example/id?api-version=2.0' ACTIONS_ID_TOKEN_REQUEST_TOKEN=$request_token
printf '{"serial":"P4-1"}' > "$tmp/body.json"
relay() { (cd "$tmp/repo" && bash scripts/infrastructure/operator-relay.sh "$@"); }
secret_free() {
  for token in "$data_token" "$approval_token" "$request_token"; do
    if grep -Fq "$token" "$CALLS" "$tmp/out" "$tmp/err" 2>/dev/null; then echo "A token leaked into arguments or output ($1)" >&2; exit 1; fi
  done
  [[ -z $(find "$tmp/repo/build-host" -mindepth 2 2>/dev/null) ]] || { echo "Token files left behind ($1)" >&2; exit 1; }
}

: > "$CALLS"
relay factory https://storage.azure.com "$tmp/body.json" > "$tmp/out" 2> "$tmp/err" || { cat "$tmp/err" >&2; exit 1; }
[[ $(cat "$tmp/out") == '{"ok":true}' ]] || { echo 'Response not printed' >&2; exit 1; }
cmp -s "$tmp/body.json" "$SENT_BODY" || { echo 'Body not sent unchanged' >&2; exit 1; }
secret_free success
# The host is confirmed against this deployment before any token is requested.
[[ $(grep -n 'resource show' "$CALLS" | cut -d: -f1) -lt $(grep -n 'get-access-token' "$CALLS" | cut -d: -f1) ]] || { echo 'Token fetched before the host was confirmed' >&2; exit 1; }

for scenario in wrong-event wrong-ref wrong-repository stale-main wrong-subscription bad-step bad-resource foreign-host no-host http-error; do
  : > "$CALLS"
  case "$scenario" in
    wrong-event) export GITHUB_EVENT_NAME=push ;;
    wrong-ref) export GITHUB_REF=refs/heads/feature/x ;;
    wrong-repository) export GITHUB_REPOSITORY=someone/Tempo ;;
    stale-main) export MOCK_HEAD=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb ;;
    wrong-subscription) export MOCK_SUBSCRIPTION=other ;;
    foreign-host) export MOCK_HOST=tempo-westeurope-worker.attacker.example ;;
    no-host) export MOCK_HOST='' ;;
    http-error) export MOCK_STATUS=409 MOCK_RESPONSE='{"error":"device_already_registered"}' ;;
  esac
  step=factory resource=https://storage.azure.com
  [[ "$scenario" == bad-step ]] && step='factory/../x'
  [[ "$scenario" == bad-resource ]] && resource=https://management.azure.com
  if relay "$step" "$resource" "$tmp/body.json" > "$tmp/out" 2> "$tmp/err"; then echo "Unexpected success: $scenario" >&2; exit 1; fi
  secret_free "$scenario"
  if [[ "$scenario" != http-error ]] && grep -q 'get-access-token' "$CALLS"; then echo "Token fetched despite: $scenario" >&2; exit 1; fi
  [[ "$scenario" != http-error ]] || grep -q 'HTTP 409 device_already_registered' "$tmp/err" || { echo 'Error code not reported' >&2; exit 1; }
  unset MOCK_HEAD MOCK_SUBSCRIPTION MOCK_HOST MOCK_STATUS MOCK_RESPONSE
  export GITHUB_EVENT_NAME=workflow_dispatch GITHUB_REF=refs/heads/main GITHUB_REPOSITORY=tinyrobotcompany/Tempo
done
# Each workflow: manual on main, its own environment and identity, its own step script.
for wf in certificate-account:tempo-ca-bootstrap factory-register:tempo-factory registry-restore:tempo-restore; do
  file="$root/.github/workflows/${wf%%:*}.yaml"
  grep -qx '  workflow_dispatch:' "$file" && [[ $(grep -c '^  [a-z_]*:$' <(sed -n '/^on:/,/^permissions:/p' "$file")) == 1 ]] || { echo "$file: not manual-only" >&2; exit 1; }
  grep -qx "    environment: ${wf#*:}" "$file" || { echo "$file: not in environment ${wf#*:}" >&2; exit 1; }
  grep -qx '          client-id: ${{ vars.OPERATOR_CLIENT_ID }}' "$file" || { echo "$file: not the operator identity" >&2; exit 1; }
  grep -qx "        run: bash scripts/${wf%%:*}.sh" "$file" || { echo "$file: wrong step script" >&2; exit 1; }
  grep -qx "      id-token: write" "$file" && ! grep -q 'environment: tempo-infrastructure' "$file" || { echo "$file: wrong token permission or environment" >&2; exit 1; }
done
echo 'PASS: relay confirms the worker host first, keeps tokens out of arguments and output, removes them, and fails closed'
