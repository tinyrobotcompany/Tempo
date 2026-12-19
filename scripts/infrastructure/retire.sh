#!/usr/bin/env bash
# Deletes the retired Python Container Apps service (cutover C4, design section 7).
# The deploy workflow runs it last, after the .NET deploy and its checks succeeded. Only
# names in the fixed set below are accepted. The Python worker goes first (it
# races the .NET timers), then the other apps and jobs, then their
# environment (which also removes its ME_ group), then the registry. Idempotent.
set -euo pipefail
: "${AZURE_SUBSCRIPTION_ID:?}"
list=${1:?usage: retire.sh <retire.json>}
worker='^rg-tempo-westeurope-compute/Microsoft\.App/containerApps/tempo-westeurope-worker$'
apps='^rg-tempo-westeurope-compute/Microsoft\.App/(containerApps|jobs)/tempo-westeurope-(api|factory|bootstrap)$'
environment='^rg-tempo-westeurope-compute/Microsoft\.App/managedEnvironments/tempo-westeurope-environment$'
registry='^rg-tempo-westeurope-data/Microsoft\.ContainerRegistry/registries/acrtempoq3daeyp6j7wci$'
names=$(jq -r '.[]' "$list")
[[ -n "$names" ]] || { echo 'retire.sh: empty list' >&2; exit 1; }
while IFS= read -r name; do
  [[ $name =~ $worker || $name =~ $apps || $name =~ $environment || $name =~ $registry ]] || { echo "retire.sh: not retirable: $name" >&2; exit 1; }
done <<< "$names"
for stage in "$worker" "$apps" "$environment" "$registry"; do
  while IFS= read -r name; do
    [[ $name =~ $stage ]] || continue
    group=${name%%/*} path=${name#*/}
    type=${path%/*} resource=${path##*/}
    # A failed lookup fails the run (set -e); only an empty result means already deleted.
    count=$(az resource list --subscription "$AZURE_SUBSCRIPTION_ID" --resource-group "$group" \
      --resource-type "$type" --name "$resource" --query 'length(@)' -o tsv)
    if [[ $count == 0 ]]; then
      echo "Already deleted: $name"
    else
      az resource delete --ids "/subscriptions/$AZURE_SUBSCRIPTION_ID/resourceGroups/$group/providers/$path"
      echo "Deleted: $name"
    fi
  done <<< "$names"
done
