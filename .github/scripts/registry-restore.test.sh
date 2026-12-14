#!/usr/bin/env bash
# Registry restore: list, dry-run check or add-only apply of one named backup,
# through exactly one relay call with a storage token (design 1.4, 9). The relay
# is a recording fake here.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/repo/scripts/infrastructure"
cp "$root/scripts/registry-restore.sh" "$tmp/repo/scripts/"
cat > "$tmp/repo/scripts/infrastructure/operator-relay.sh" <<'MOCK'
#!/usr/bin/env bash
echo "$1 $2" >> "$CALLS"
cp "$3" "$SENT_BODY"
[[ "${MOCK_FAIL:-0}" == 0 ]] || { echo 'Operator step registry-restore failed: HTTP 404 backup_not_found' >&2; exit 1; }
if jq -e '.backup == null' "$3" >/dev/null; then
  printf '{"backups":["device-registry/2026/12/13/20261213T031700Z.json","device-registry/2026/12/14/20261214T031700Z.json"]}\n'
else
  jq -c '{backup, applied: .apply, missing: 2, differing: 1, identical: 40, created: (if .apply then 2 else 0 end)}' "$3"
fi
MOCK
export CALLS="$tmp/calls" SENT_BODY="$tmp/sent" GITHUB_ACTIONS=true GITHUB_STEP_SUMMARY="$tmp/summary"
name=device-registry/2026/12/14/20261214T031700Z.json
run="$tmp/repo/scripts/registry-restore.sh"
call() { : > "$CALLS"; : > "$tmp/summary"; out=$(BACKUP_NAME="$1" APPLY="$2" bash "$run"); }

call '' false
[[ $(cat "$CALLS") == 'registry-restore https://storage.azure.com' ]] || { echo 'Expected one restore relay call with a storage token' >&2; exit 1; }
jq -e '. == {backup: null, apply: false}' "$SENT_BODY" >/dev/null || { echo 'List body wrong' >&2; exit 1; }
grep -q "$name" <<<"$out"; grep -q "$name" "$tmp/summary"
call "$name" false
jq -e --arg n "$name" '. == {backup: $n, apply: false}' "$SENT_BODY" >/dev/null || { echo 'Check body wrong' >&2; exit 1; }
grep -q 'Checked .*: 2 missing, 1 differing, 40 identical; nothing written' <<<"$out"
call "$name" true
jq -e --arg n "$name" '. == {backup: $n, apply: true}' "$SENT_BODY" >/dev/null || { echo 'Apply body wrong' >&2; exit 1; }
grep -q 'Applied .*: 2 missing rows added, 1 differing left unchanged, 40 identical' <<<"$out"
grep -q 'Applied' "$tmp/summary"
[[ -z $(find "$tmp/repo/build-host" -type f 2>/dev/null) ]] || { echo 'Request body left behind' >&2; exit 1; }
: > "$CALLS"
if BACKUP_NAME="$name" APPLY=false MOCK_FAIL=1 bash "$run" >/dev/null 2>"$tmp/err"; then echo 'Relay failure reported as success' >&2; exit 1; fi
grep -q backup_not_found "$tmp/err"

# Guards fail before anything reaches the relay.
for scenario in outside-actions apply-without-name bad-apply traversal wrong-prefix not-json; do
  : > "$CALLS"
  (
    backup=$name apply=false
    case "$scenario" in
      outside-actions) unset GITHUB_ACTIONS ;;
      apply-without-name) backup='' apply=true ;;
      bad-apply) apply=yes ;;
      traversal) backup='device-registry/../secrets/2026/12/14/20261214T031700Z.json' ;;
      wrong-prefix) backup=other/2026/12/14/20261214T031700Z.json ;;
      not-json) backup=device-registry/2026/12/14/20261214T031700Z.txt ;;
    esac
    if BACKUP_NAME="$backup" APPLY="$apply" bash "$run" >/dev/null 2>&1; then echo "Unexpected success: $scenario" >&2; exit 1; fi
  )
  [[ ! -s "$CALLS" ]] || { echo "Relay called despite $scenario" >&2; exit 1; }
done
echo 'PASS: registry restore lists, checks or adds only missing rows from one named backup, with one relay call'
