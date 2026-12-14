#!/usr/bin/env bash
# Admit one device's PUBLIC identity key to DeviceRegistry through the worker's
# factory relay route (design 1.4). Runs only from the approval-gated "Factory
# device registration" workflow on main: the relay needs that run's single-use
# GitHub approval token. Accepts only a public key, a serial and the expected ID.
#
#   MANUFACTURING_PUBLIC_KEY_B64, MANUFACTURING_SERIAL, EXPECTED_DEVICE_ID
set -euo pipefail
cd "$(dirname "$0")/.."
(($# == 0)) || { echo 'No options: run the "Factory device registration" workflow' >&2; exit 2; }
[[ "${GITHUB_ACTIONS:-}" == true ]] || { echo 'Refusing: run the "Factory device registration" workflow on main.' >&2; exit 1; }
serial="${MANUFACTURING_SERIAL:-}" expected="${EXPECTED_DEVICE_ID:-}"
b64=${MANUFACTURING_PUBLIC_KEY_B64:-}
[[ "$b64" =~ ^[A-Za-z0-9+/=]+$ && ${#b64} -ge 100 && ${#b64} -le 1400 ]] || { echo 'Set MANUFACTURING_PUBLIC_KEY_B64 to the base64 PEM printed by factory-lockdown.mjs' >&2; exit 1; }
pem=$(base64 -d <<<"$b64" 2>/dev/null) || { echo 'Public key is not valid base64' >&2; exit 1; }
# Only a single P-256 PUBLIC key is accepted; anything private is refused unread.
if grep -qi private <<<"$pem"; then echo 'Refusing: that is not a public key. Do not share it.' >&2; exit 1; fi
[[ $(grep -c -- '-----BEGIN PUBLIC KEY-----' <<<"$pem") == 1 ]] || { echo 'Expected exactly one PEM public key' >&2; exit 1; }
grep -q 'prime256v1\|P-256' <<<"$(openssl pkey -pubin -noout -text <<<"$pem" 2>/dev/null)" || { echo 'Not an EC P-256 public key' >&2; exit 1; }
[[ "$serial" =~ ^[A-Za-z0-9._-]{1,64}$ ]] || { echo 'Serial must be 1-64 letters, digits, dot, underscore or dash' >&2; exit 1; }
id=$(openssl pkey -pubin -outform DER <<<"$pem" | shasum -a 256 | cut -c1-32)
[[ "$expected" == "$id" ]] || { echo "Device ID $id does not match the expected ID; check you copied the right unit's key" >&2; exit 1; }

mkdir -p build-host/operator-relay
body=$(mktemp build-host/operator-relay/factory.XXXXXX)
trap 'rm -f "$body"' EXIT
jq -n --arg pem "$pem"$'\n' --arg serial "$serial" '{public_key: $pem, serial: $serial}' > "$body"
reply=$(bash scripts/infrastructure/operator-relay.sh factory https://storage.azure.com "$body")
hostname=$(jq -er '.hostname' <<<"$reply")
echo "Registered device $id (serial $serial) as $hostname."
printf '## Factory registration\n\nDevice `%s` (serial `%s`) admitted as `%s`.\n' "$id" "$serial" "$hostname" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
