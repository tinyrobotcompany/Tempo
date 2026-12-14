#!/usr/bin/env bash
# Factory registration: public-key-only input checked before anything leaves the
# runner, then exactly one relay call (design 1.4). The relay itself is tested in
# operator-relay.test.sh; here it is a recording fake.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/repo/scripts/infrastructure"
cp "$root/scripts/factory-register.sh" "$tmp/repo/scripts/"
cat > "$tmp/repo/scripts/infrastructure/operator-relay.sh" <<'MOCK'
#!/usr/bin/env bash
echo "$1 $2" >> "$CALLS"
cp "$3" "$SENT_BODY"
[[ "${MOCK_FAIL:-0}" == 0 ]] || { echo 'Operator step factory failed: HTTP 409 device_already_registered' >&2; exit 1; }
printf '{"hostname":"d-%s.tempo.tinyrobotcompany.io"}\n' "$EXPECTED_DEVICE_ID"
MOCK
# Test-only keys generated here.
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$tmp/private.pem" 2>/dev/null
openssl pkey -in "$tmp/private.pem" -pubout -out "$tmp/public.pem"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 2>/dev/null | openssl pkey -pubout > "$tmp/rsa.pem"
id=$(openssl pkey -pubin -in "$tmp/public.pem" -outform DER | shasum -a 256 | cut -c1-32)
export CALLS="$tmp/calls" SENT_BODY="$tmp/sent" GITHUB_ACTIONS=true GITHUB_STEP_SUMMARY="$tmp/summary"
MANUFACTURING_PUBLIC_KEY_B64=$(base64 < "$tmp/public.pem" | tr -d '\n')
export MANUFACTURING_PUBLIC_KEY_B64 MANUFACTURING_SERIAL=P4-PROTO-001 EXPECTED_DEVICE_ID=$id
run="$tmp/repo/scripts/factory-register.sh"

: > "$CALLS"; out=$(bash "$run")
[[ $(cat "$CALLS") == 'factory https://storage.azure.com' ]] || { echo 'Expected one factory relay call with a storage token' >&2; exit 1; }
jq -e --rawfile pem "$tmp/public.pem" '. == {public_key: $pem, serial: "P4-PROTO-001"}' "$SENT_BODY" >/dev/null || { echo 'Body is not exactly the PEM and serial' >&2; exit 1; }
grep -q "Registered device $id (serial P4-PROTO-001) as d-$id.tempo.tinyrobotcompany.io" <<<"$out"
grep -q "$id" "$tmp/summary"
[[ -z $(find "$tmp/repo/build-host" -type f 2>/dev/null) ]] || { echo 'Request body left behind' >&2; exit 1; }
: > "$CALLS"
if MOCK_FAIL=1 bash "$run" >/dev/null 2>"$tmp/err"; then echo 'Relay failure reported as success' >&2; exit 1; fi
grep -q device_already_registered "$tmp/err"

# Guards fail before anything reaches the relay.
for scenario in outside-actions local-flag private-key rsa-key two-keys bad-base64 serial-empty serial-long serial-chars wrong-id no-id; do
  : > "$CALLS"
  (
    extra=()
    case "$scenario" in
      outside-actions) unset GITHUB_ACTIONS ;;
      local-flag) extra=(--i-am-the-operator) ;;
      private-key) MANUFACTURING_PUBLIC_KEY_B64=$(base64 < "$tmp/private.pem" | tr -d '\n'); export MANUFACTURING_PUBLIC_KEY_B64 ;;
      rsa-key) MANUFACTURING_PUBLIC_KEY_B64=$(base64 < "$tmp/rsa.pem" | tr -d '\n'); export MANUFACTURING_PUBLIC_KEY_B64 ;;
      two-keys) MANUFACTURING_PUBLIC_KEY_B64=$(cat "$tmp/public.pem" "$tmp/public.pem" | base64 | tr -d '\n'); export MANUFACTURING_PUBLIC_KEY_B64 ;;
      bad-base64) export MANUFACTURING_PUBLIC_KEY_B64='not base64!' ;;
      serial-empty) export MANUFACTURING_SERIAL= ;;
      serial-long) MANUFACTURING_SERIAL=$(printf 'a%.0s' $(seq 65)); export MANUFACTURING_SERIAL ;;
      serial-chars) export MANUFACTURING_SERIAL='P4 001;rm' ;;
      wrong-id) export EXPECTED_DEVICE_ID=00000000000000000000000000000000 ;;
      no-id) export EXPECTED_DEVICE_ID= ;;
    esac
    if bash "$run" ${extra[@]+"${extra[@]}"} >/dev/null 2>&1; then echo "Unexpected success: $scenario" >&2; exit 1; fi
  )
  [[ ! -s "$CALLS" ]] || { echo "Relay called despite $scenario" >&2; exit 1; }
done
echo 'PASS: factory registration accepts one public P-256 key and serial, then makes exactly one relay call'
