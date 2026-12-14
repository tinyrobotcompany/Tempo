#!/usr/bin/env bash
# CA account bootstrap for one CA, idempotent (design 3.4), through the worker's
# ca-account relay route with this run's Key Vault token (design 1.4). Runs only
# from the approval-gated "Certificate CA account bootstrap" workflow on main.
# The DNS credential exists only in a private request file, removed on exit.
#
#   ACME_CA (staging|production), ACME_CONTACT_EMAIL, ACCEPTED_ACME_TERMS_URL,
#   SPACESHIP_CREDENTIALS ({"key":"…","secret":"…"})
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "${GITHUB_ACTIONS:-}" == true ]] || { echo 'Refusing: run the "Certificate CA account bootstrap" workflow on main.' >&2; exit 1; }
[[ "${ACME_CA:-}" == staging || "${ACME_CA:-}" == production ]] || { echo 'Choose the CA: staging or production' >&2; exit 1; }
[[ "${ACME_CONTACT_EMAIL:-}" =~ ^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$ ]] || { echo 'Set environment variable ACME_CONTACT_EMAIL' >&2; exit 1; }
[[ "${ACCEPTED_ACME_TERMS_URL:-}" =~ ^https://letsencrypt\.org/documents/[A-Za-z0-9._-]+\.pdf$ ]] || { echo 'Set environment variable ACCEPTED_ACME_TERMS_URL to the agreement you accepted' >&2; exit 1; }
# Validate without printing it.
jq -e 'type == "object" and (keys == ["key", "secret"]) and (.key | type == "string" and length > 0) and (.secret | type == "string" and length > 0)' \
  <<<"${SPACESHIP_CREDENTIALS:-}" >/dev/null 2>&1 || { echo 'Set secret SPACESHIP_CREDENTIALS to {"key":"...","secret":"..."}' >&2; exit 1; }

mkdir -p build-host/operator-relay
umask 077
body=$(mktemp build-host/operator-relay/ca-account.XXXXXX)
trap 'rm -f "$body"' EXIT
jq -n '{ca: env.ACME_CA, contact: env.ACME_CONTACT_EMAIL, accepted_terms: env.ACCEPTED_ACME_TERMS_URL, dns_credentials: (env.SPACESHIP_CREDENTIALS | fromjson)}' > "$body"
reply=$(bash scripts/infrastructure/operator-relay.sh ca-account https://vault.azure.net "$body")
created=$(jq -er '.created | if . then "new account registered" else "existing account reused" end' <<<"$reply")
echo "CA account for $ACME_CA is ready ($created)."
printf '## CA account bootstrap\n\nCA `%s`: %s. DNS credentials and the ACME account are in Key Vault.\n' "$ACME_CA" "$created" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
