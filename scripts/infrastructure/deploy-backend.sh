#!/usr/bin/env bash
# Deploys the promoted .NET backend package (design 6.3) after the Bicep
# deployment: download the backend-package-<run id> release, verify it against
# the reviewed backendPackageSha256, zip-deploy each Functions app, then smoke
# test. Usage: deploy-backend.sh <deployment outputs JSON>.
set -euo pipefail
cd "$(dirname "$0")/../.."
: "${AZURE_SUBSCRIPTION_ID:?}"
outputs=$1
value() { jq -r --arg name "$1" '.[$name].value // ""' "$outputs"; }
run_id=$(value backendBuildRunId)
expected=$(value backendPackageSha256)
if [[ -z "$run_id" && -z "$expected" ]]; then
  echo 'No backend package is promoted in main.bicep; nothing to deploy.'
  exit 0
fi
group=$(value functionsResourceGroup)
api=$(value deviceApiName)
worker=$(value workerAppName)
enroll=$(value enrollHostName)
domain=$(value enrollDomain)
[[ "$run_id" =~ ^[0-9]+$ && "$expected" =~ ^[0-9a-f]{64}$ ]] || { echo 'Invalid backendBuildRunId or backendPackageSha256' >&2; exit 1; }
for name in "$group" "$api" "$worker"; do
  [[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,89}$ ]] || { echo 'Invalid Functions app output' >&2; exit 1; }
done
[[ "$enroll" =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$ ]] || { echo 'Invalid enroll host name' >&2; exit 1; }
[[ "$domain" =~ ^(off|issue|serve)$ ]] || { echo 'Invalid enrollDomain' >&2; exit 1; }

package=build-host/backend-package
rm -rf "$package"
mkdir -p "$package"
gh release download "backend-package-$run_id" --dir "$package" --pattern device-api.zip --pattern worker.zip --pattern SHA256SUMS
# SHA256SUMS is pinned by the reviewed hash, and pins exactly the two zips.
[[ $(sha256sum "$package/SHA256SUMS" | cut -d' ' -f1) == "$expected" ]] || { echo 'SHA256SUMS does not match backendPackageSha256' >&2; exit 1; }
[[ $(cut -d' ' -f3 "$package/SHA256SUMS" | LC_ALL=C sort | tr '\n' ' ') == 'device-api.zip worker.zip ' ]] || { echo 'SHA256SUMS must list exactly device-api.zip and worker.zip' >&2; exit 1; }
(cd "$package" && sha256sum -c --strict SHA256SUMS) || { echo 'A package zip does not match SHA256SUMS' >&2; exit 1; }

az functionapp deployment source config-zip --subscription "$AZURE_SUBSCRIPTION_ID" -g "$group" -n "$api" --src "$package/device-api.zip" -o none
az functionapp deployment source config-zip --subscription "$AZURE_SUBSCRIPTION_ID" -g "$group" -n "$worker" --src "$package/worker.zip" -o none

functions() {
  az functionapp function list --subscription "$AZURE_SUBSCRIPTION_ID" -g "$group" -n "$1" --query '[].name' -o tsv | sed "s|^$1/||" | LC_ALL=C sort | tr '\n' ' '
}
# The operator routes and timers must never be on the public device API.
[[ $(functions "$api") == 'Device Fallback Health ' ]] || { echo "$api: unexpected function list" >&2; exit 1; }
[[ $(functions "$worker") == 'DeviceLane DnsLane OperatorCaAccount OperatorFactory OperatorRegistryRestore RegistryBackup ' ]] || { echo "$worker: unexpected function list" >&2; exit 1; }

# For a Flex app only the ARM resource carries the host name; functionapp show leaves it empty.
host=$(az resource show --subscription "$AZURE_SUBSCRIPTION_ID" -g "$group" -n "$api" --resource-type Microsoft.Web/sites --query properties.defaultHostName -o tsv)
[[ "$host" =~ ^[a-z0-9.-]+\.azurewebsites\.net$ ]] || { echo 'Invalid device API host name' >&2; exit 1; }
[[ $(curl -fsS --max-time 30 --retry 5 --retry-all-errors "https://$host/health") == '{"status":"ok"}' ]] || { echo 'Health check failed' >&2; exit 1; }
# A pure decode error: proves the device route without touching storage.
status=$(curl -sS --max-time 30 -X POST -H 'Content-Type: application/json' --data '{}' \
  -D "$package/device.headers" -o "$package/device.body" -w '%{http_code}' "https://$host/v1/device")
[[ "$status" == 400 && $(cat "$package/device.body") == '{"error":"invalid_fields"}' ]] || { echo 'Device route smoke check failed' >&2; exit 1; }
grep -qi '^cache-control: no-store' "$package/device.headers" || { echo 'Device route lost Cache-Control: no-store' >&2; exit 1; }
# Cutover C2: the enroll name serves the API over a certificate chain curl trusts.
if [[ "$domain" != off ]]; then
  [[ $(curl -fsS --max-time 30 --retry 5 --retry-all-errors "https://$enroll/health") == '{"status":"ok"}' ]] || { echo 'Enroll name health check failed' >&2; exit 1; }
fi
if [[ "$domain" == issue ]]; then
  echo '::warning::Set enrollDomain to serve in main.bicep now the enroll certificate exists: until then each deployment re-binds the name without TLS first.'
fi
echo "Deployed backend package $run_id to $api and $worker; smoke checks passed."
