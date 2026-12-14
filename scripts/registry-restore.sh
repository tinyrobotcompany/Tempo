#!/usr/bin/env bash
# Device-registry restore (design 9) through the worker's registry-restore relay
# route with this run's storage token (design 1.4). Runs only from the
# approval-gated "Device registry restore" workflow on main.
#   BACKUP_NAME empty: list the ten newest backups.
#   BACKUP_NAME set, APPLY=false: compare that backup with the registry; write nothing.
#   BACKUP_NAME set, APPLY=true: add the missing rows only; never overwrite or delete.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "${GITHUB_ACTIONS:-}" == true ]] || { echo 'Refusing: run the "Device registry restore" workflow on main.' >&2; exit 1; }
backup=${BACKUP_NAME:-} apply=${APPLY:-false}
[[ "$apply" == true || "$apply" == false ]] || { echo 'APPLY must be true or false' >&2; exit 1; }
if [[ -z "$backup" ]]; then
  [[ "$apply" == false ]] || { echo 'Name the backup to apply; run once without a name to list them' >&2; exit 1; }
else
  [[ "$backup" =~ ^device-registry/[0-9]{4}/[0-9]{2}/[0-9]{2}/[0-9]{8}T[0-9]{6}Z\.json$ ]] || { echo 'Backup name must look like device-registry/YYYY/MM/DD/YYYYMMDDTHHMMSSZ.json' >&2; exit 1; }
fi

mkdir -p build-host/operator-relay
body=$(mktemp build-host/operator-relay/registry-restore.XXXXXX)
trap 'rm -f "$body"' EXIT
jq -n --arg backup "$backup" --argjson apply "$apply" '{backup: (if $backup == "" then null else $backup end), apply: $apply}' > "$body"
reply=$(bash scripts/infrastructure/operator-relay.sh registry-restore https://storage.azure.com "$body")
if [[ -z "$backup" ]]; then
  summary=$(jq -er '"Newest backups:\n" + (.backups | map("- `" + . + "`") | join("\n"))' <<<"$reply")
elif [[ "$apply" == true ]]; then
  summary=$(jq -er '"Applied `\(.backup)`: \(.missing) missing rows added, \(.differing) differing left unchanged, \(.identical) identical (\(.created) created)."' <<<"$reply")
else
  summary=$(jq -er '"Checked `\(.backup)`: \(.missing) missing, \(.differing) differing, \(.identical) identical; nothing written."' <<<"$reply")
fi
echo "$summary"
printf '## Device registry restore\n\n%s\n' "$summary" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
