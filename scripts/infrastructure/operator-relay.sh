#!/usr/bin/env bash
# Caller-token relay (design 1.4): POST one operator step to the worker with this
# run's data-plane token and a single-use GitHub approval token for the step.
# Usage: operator-relay.sh <step> <resource> <body.json>; prints the JSON reply.
# Neither token ever appears in arguments, output or anywhere but private files
# under build-host/ that are removed on exit.
set -euo pipefail
cd "$(dirname "$0")/../.."
step=${1:?step} resource=${2:?resource} body=${3:?body}
[[ "${GITHUB_ACTIONS:-}" == true && "${GITHUB_EVENT_NAME:-}" == workflow_dispatch && "${GITHUB_REF:-}" == refs/heads/main ]] || { echo 'Expected manual run on main' >&2; exit 1; }
[[ "${GITHUB_REPOSITORY:-}" == tinyrobotcompany/Tempo ]] || { echo 'Unexpected repository' >&2; exit 1; }
: "${AZURE_SUBSCRIPTION_ID:?}" "${AZURE_TENANT_ID:?}" "${GITHUB_SHA:?}" "${ACTIONS_ID_TOKEN_REQUEST_URL:?}" "${ACTIONS_ID_TOKEN_REQUEST_TOKEN:?}"
[[ "$step" =~ ^[a-z][a-z-]{0,31}$ ]] || { echo 'Invalid step' >&2; exit 1; }
[[ "$resource" == https://storage.azure.com || "$resource" == https://vault.azure.net ]] || { echo 'Invalid resource' >&2; exit 1; }
[[ -f "$body" && $(wc -c <"$body") -le 8192 ]] || { echo 'Missing or oversized request body' >&2; exit 1; }
[[ $(git ls-remote origin refs/heads/main | cut -f1) == "$GITHUB_SHA" ]] || { echo 'Main changed since this run started' >&2; exit 1; }
[[ $(az account show --query id -o tsv) == "$AZURE_SUBSCRIPTION_ID" && $(az account show --query tenantId -o tsv) == "$AZURE_TENANT_ID" ]] || { echo 'Wrong Azure context' >&2; exit 1; }

# The worker's host name must belong to this deployment before it may receive a
# token: a released or reassigned *.azurewebsites.net name never gets one.
site="/subscriptions/$AZURE_SUBSCRIPTION_ID/resourceGroups/rg-tempo-westeurope-compute/providers/Microsoft.Web/sites/tempo-westeurope-worker"
host=$(az resource show --ids "$site" --query properties.defaultHostName -o tsv)
[[ "$host" =~ ^[a-z0-9-]+\.azurewebsites\.net$ ]] || { echo 'The worker app of this deployment was not found' >&2; exit 1; }

mkdir -p build-host/operator-relay
umask 077
work=$(mktemp -d build-host/operator-relay/run.XXXXXX)
trap 'rm -rf "$work"' EXIT
token=$(az account get-access-token --resource "$resource" --query accessToken -o tsv)
[[ -n "$token" ]] || { echo 'No data-plane token' >&2; exit 1; }
printf 'Authorization: Bearer %s' "$token" > "$work/authorization"
printf 'Authorization: bearer %s' "$ACTIONS_ID_TOKEN_REQUEST_TOKEN" > "$work/request"
curl -sS --fail --max-time 30 -H "@$work/request" -o "$work/approval.json" "$ACTIONS_ID_TOKEN_REQUEST_URL&audience=tempo-operator-$step"
approval=$(jq -er '.value | select(type == "string" and length > 0)' "$work/approval.json") || { echo 'No GitHub approval token' >&2; exit 1; }
printf 'X-Tempo-Approval: %s' "$approval" > "$work/approval"
unset token approval
status=$(curl -sS --max-time 120 -X POST -H "@$work/authorization" -H "@$work/approval" -H 'Content-Type: application/json' \
  --data-binary "@$body" -o "$work/reply.json" -w '%{http_code}' "https://$host/operator/v1/$step")
if [[ "$status" != 200 ]]; then
  echo "Operator step $step failed: HTTP $status $(jq -r '.error // .detail // "no error code"' "$work/reply.json" 2>/dev/null || echo 'no error code')" >&2
  exit 1
fi
jq -c . "$work/reply.json"
