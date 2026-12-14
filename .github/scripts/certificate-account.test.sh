#!/usr/bin/env bash
# CA account bootstrap: inputs checked before anything leaves the runner, the DNS
# credential only in a private, removed request file, then exactly one relay call
# with a Key Vault token (design 1.4, 3.4). The relay is a recording fake here.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/repo/scripts/infrastructure"
cp "$root/scripts/certificate-account.sh" "$tmp/repo/scripts/"
cat > "$tmp/repo/scripts/infrastructure/operator-relay.sh" <<'MOCK'
#!/usr/bin/env bash
echo "$1 $2" >> "$CALLS"
[[ $(stat -c %a "$3" 2>/dev/null || stat -f %Lp "$3") == 600 ]] || exit 95
cp "$3" "$SENT_BODY"
[[ "${MOCK_FAIL:-0}" == 0 ]] || { echo 'Operator step ca-account failed: HTTP 409 terms_not_accepted' >&2; exit 1; }
printf '{"ca":"%s","created":false}\n' "$ACME_CA"
MOCK
export CALLS="$tmp/calls" SENT_BODY="$tmp/sent" GITHUB_ACTIONS=true GITHUB_STEP_SUMMARY="$tmp/summary"
export ACME_CA=staging ACME_CONTACT_EMAIL=ops@example.com ACCEPTED_ACME_TERMS_URL=https://letsencrypt.org/documents/LE-SA-v1.8-July-06-2026.pdf
export SPACESHIP_CREDENTIALS='{ "key": "k", "secret": "s3cr3t-value" }'
run="$tmp/repo/scripts/certificate-account.sh"

: > "$CALLS"; out=$(bash "$run" 2>&1)
[[ $(cat "$CALLS") == 'ca-account https://vault.azure.net' ]] || { echo 'Expected one ca-account relay call with a Key Vault token' >&2; exit 1; }
jq -e '. == {ca: "staging", contact: "ops@example.com", accepted_terms: "https://letsencrypt.org/documents/LE-SA-v1.8-July-06-2026.pdf", dns_credentials: {key: "k", secret: "s3cr3t-value"}}' "$SENT_BODY" >/dev/null || { echo 'Unexpected request body' >&2; exit 1; }
grep -q 'CA account for staging is ready (existing account reused)' <<<"$out"
grep -q 'staging' "$tmp/summary"
if grep -q 's3cr3t-value' <<<"$out$(cat "$tmp/summary")"; then echo 'Credential printed' >&2; exit 1; fi
[[ -z $(find "$tmp/repo/build-host" -type f 2>/dev/null) ]] || { echo 'Request body with the credential left behind' >&2; exit 1; }
: > "$CALLS"
if MOCK_FAIL=1 bash "$run" >/dev/null 2>"$tmp/err"; then echo 'Relay failure reported as success' >&2; exit 1; fi
grep -q terms_not_accepted "$tmp/err"
[[ -z $(find "$tmp/repo/build-host" -type f 2>/dev/null) ]] || { echo 'Request body left behind after failure' >&2; exit 1; }

# Guards fail before anything reaches the relay.
for scenario in outside-actions ca email terms creds-shape creds-extra creds-empty; do
  : > "$CALLS"
  (
    case "$scenario" in
      outside-actions) unset GITHUB_ACTIONS ;;
      ca) export ACME_CA=prod ;;
      email) export ACME_CONTACT_EMAIL='not an email' ;;
      terms) export ACCEPTED_ACME_TERMS_URL=https://example.com/terms.pdf ;;
      creds-shape) export SPACESHIP_CREDENTIALS='["k","s"]' ;;
      creds-extra) export SPACESHIP_CREDENTIALS='{"key":"k","secret":"s","x":1}' ;;
      creds-empty) export SPACESHIP_CREDENTIALS='{"key":"k","secret":""}' ;;
    esac
    if bash "$run" >/dev/null 2>&1; then echo "Unexpected success: $scenario" >&2; exit 1; fi
  )
  [[ ! -s "$CALLS" ]] || { echo "Relay called despite $scenario" >&2; exit 1; }
done
echo 'PASS: CA bootstrap validates inputs, keeps the credential in a private removed file, and makes one relay call'
