#!/usr/bin/env bash
# Factory lockdown: dry-run safety, host refusals, confirmed step order, key
# handling through a pipe, resumability, verification and identity extraction.
# Uses a stateful espefuse mock; no device or real eFuse is involved.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin" "$tmp/build" "$tmp/unit" "$tmp/repo/scripts"
# Run a copy, so the production config gate next to it can be a stub or #57's real one.
cp "$root/scripts/factory-lockdown.mjs" "$tmp/repo/scripts/"
run="$tmp/repo/scripts/factory-lockdown.mjs"
cat > "$tmp/stub-gate.mjs" <<'JS'
import fs from 'node:fs';
fs.appendFileSync(process.env.CALLS, 'gate ' + process.argv.slice(2).join(' ') + '\n');
process.exit(process.env.MOCK_GATE === 'reject' ? 1 : 0);
JS
cp "$tmp/stub-gate.mjs" "$tmp/repo/scripts/secure-build.mjs"
fail() { echo "FAIL: $*" >&2; exit 1; }

cat > "$tmp/bin/espefuse" <<'MOCK'
#!/usr/bin/env node
const fs = require('node:fs');
let args = process.argv.slice(2);
fs.appendFileSync(process.env.CALLS, 'espefuse ' + args.join(' ') + '\n');
const statePath = process.env.EFUSE_STATE;
const state = JSON.parse(fs.readFileSync(statePath, 'utf8'));
const raw = name => parseInt(state[name].raw_value, 16);
const put = (name, value, extra = {}) => Object.assign(state[name], { raw_value: '0x' + value.toString(16) }, extra);
// Skip the global options: --chip X, --port P / --virt --path-efuse-file F / --do-not-confirm.
while (args.length && args[0].startsWith('--')) {
  args = args.slice(['--chip', '--port', '--path-efuse-file'].includes(args[0]) ? 2 : 1);
}
const [command, ...rest] = args;
if (command === 'summary') {
  fs.writeFileSync(rest[rest.indexOf('--file') + 1], JSON.stringify(state));
} else if (command === 'burn-key') {
  const [block, path, purpose] = rest;
  const index = Number(block.at(-1));
  const digest = purpose.startsWith('SECURE_BOOT_DIGEST');
  // Keys must arrive through an inherited descriptor, never a regular file.
  if (!digest && fs.statSync(path).isFile()) process.exit(41);
  const data = fs.readFileSync(path);
  if (!digest) {
    if (data.length !== 32) process.exit(42);
    fs.appendFileSync(process.env.KEYS, data.toString('hex') + '\n');
    put('RD_DIS', raw('RD_DIS') | 1 << index);
  }
  // MOCK_DIGEST_CORRUPT simulates a digest burn that reads back wrong.
  const stored = digest && process.env.MOCK_DIGEST_CORRUPT === block ? 'ff'.repeat(32) : data.toString('hex');
  put(block, digest ? BigInt('0x' + stored) : 0, { readable: digest, writeable: false });
  state['KEY_PURPOSE_' + index].value = purpose;
} else if (command === 'burn-efuse') {
  for (let i = 0; i < rest.length; i += 2) {
    if (rest[i] !== process.env.MOCK_STUCK) put(rest[i], Number(rest[i + 1]));
  }
} else if (command === 'write-protect-efuse') {
  put('WR_DIS', raw('WR_DIS') | 1);
} else {
  process.exit(99);
}
fs.writeFileSync(statePath, JSON.stringify(state));
MOCK
cat > "$tmp/bin/esptool" <<'MOCK'
#!/usr/bin/env bash
echo "esptool $* (cwd $(pwd -P))" >> "$CALLS"
MOCK
cat > "$tmp/bin/espsecure" <<'MOCK'
#!/usr/bin/env bash
case "$1" in
  verify-signature) [[ -z "${MOCK_BADSIG:-}" || "$*" != *"$MOCK_BADSIG"* ]] ;;
  digest-sbv2-public-key) shasum -a 256 "$3" | cut -c1-64 | xxd -r -p > "${@: -1}" ;;
  *) exit 99 ;;
esac
MOCK
chmod +x "$tmp/bin/"*
export PATH="$tmp/bin:$PATH" CALLS="$tmp/calls" EFUSE_STATE="$tmp/state.json" KEYS="$tmp/keys"

blank_state() {
  rm -f "$tmp/unit/key-burns.json" # a fresh chip has no burn journal
  node - "$EFUSE_STATE" "${1:-3}" "${2:-}" <<'JS'
const fs = require('node:fs');
const [path, major, preset] = process.argv.slice(2);
const names = ['WR_DIS', 'RD_DIS', 'SPI_BOOT_CRYPT_CNT', 'SECURE_BOOT_EN', 'DIS_DOWNLOAD_MANUAL_ENCRYPT',
  'ENABLE_SECURITY_DOWNLOAD', 'DIS_DOWNLOAD_MODE', 'SECURE_BOOT_AGGRESSIVE_REVOKE', 'DIS_DIRECT_BOOT',
  'DIS_PAD_JTAG', 'DIS_USB_JTAG', 'SOFT_DIS_JTAG', 'SPI_DOWNLOAD_MSPI_DIS',
  'SECURE_BOOT_KEY_REVOKE0', 'SECURE_BOOT_KEY_REVOKE1', 'SECURE_BOOT_KEY_REVOKE2'];
const state = {};
for (const n of names) state[n] = { raw_value: '0x0', value: 0, readable: true, writeable: true };
// espefuse reports the factory MAC as "aa:bb:cc:dd:ee:ff (OK)".
state.MAC = { raw_value: '0x30eda0000001', value: (process.env.MOCK_MAC ?? '30:ED:A0:00:00:01') + ' (OK)', readable: true, writeable: false };
state.WAFER_VERSION_MAJOR = { raw_value: '0x' + Number(major).toString(16), value: Number(major), readable: true, writeable: true };
for (let i = 0; i < 6; i++) {
  state['BLOCK_KEY' + i] = { raw_value: '0x0', value: '', readable: true, writeable: true };
  state['KEY_PURPOSE_' + i] = { raw_value: '0x0', value: 'USER', readable: true, writeable: true };
}
if (preset) state[preset].raw_value = '0x1';
fs.writeFileSync(path, JSON.stringify(state));
JS
}

# Test-only keys generated here; none is a real Tempo key.
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$tmp/sign.pem" 2>/dev/null
openssl pkey -in "$tmp/sign.pem" -pubout -out "$tmp/sign-pub.pem"
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$tmp/id.pem" 2>/dev/null
openssl pkey -in "$tmp/id.pem" -pubout -out "$tmp/id-pub.pem"
openssl pkey -in "$tmp/id.pem" -pubout -out "$tmp/ec-sign-pub.pem"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$tmp/backup.pem" 2>/dev/null
openssl pkey -in "$tmp/backup.pem" -pubout -out "$tmp/backup-pub.pem"
b=$tmp/build sg=$tmp/signed
mkdir -p "$sg"
write_build_inner() {
  node - "$b" "$sg" "$tmp/sign-pub.pem" "$tmp/sign.pem" "$@" <<'JS'
const fs = require('node:fs');
const { createHash } = require('node:crypto');
const { execFileSync } = require('node:child_process');
const [build, signed, publicKey, signingKey, ...changes] = process.argv.slice(2);
// Factory-relevant lines of a #57 production sdkconfig (the gate itself is stubbed or real).
const config = { CONFIG_IDF_TARGET: '"esp32p4"', CONFIG_SECURE_FLASH_ENCRYPTION_KEY_SOURCE_EFUSES: 'y',
  CONFIG_SECURE_FLASH_ENCRYPTION_AES128: 'y', CONFIG_PARTITION_TABLE_OFFSET: '0x10000',
  CONFIG_TEMPO_IDENTITY_HMAC_KEY_ID: '5', CONFIG_SECURE_INSECURE_ALLOW_DL_MODE: 'y' };
// Layout ab-8mb-secure-v1: a 0xD000-byte signed bootloader fits below the table at 0x10000.
const images = { 'bootloader.bin': [0x2000, 0xD000], 'partition-table.bin': [0x10000, 0xC00],
  'ota_data_initial.bin': [0x17000, 0x2000], 'weather_station.bin': [0x20000, 0x10000] };
let tamper = false, extra = false, key = publicKey, omit = '', sigKey = signingKey, noSig = false, rewrite = '', salt = '32';
for (const change of changes) {
  const [name, value] = change.split('=');
  if (name === 'BOOTLOADER_SIZE') images['bootloader.bin'][1] = parseInt(value, 16);
  else if (name === 'TABLE_AT') images['partition-table.bin'][0] = parseInt(value, 16);
  else if (name === 'TAMPER') tamper = true;
  else if (name === 'EXTRA') extra = true;
  else if (name === 'RELEASE_KEY') key = value;
  else if (name === 'OMIT_SUM') omit = value;
  else if (name === 'SIG_KEY') sigKey = value;
  else if (name === 'NO_SIG') noSig = true;
  else if (name === 'SIG_SALT') salt = value;
  else if (name === 'REWRITE') rewrite = value;
  else if (value === '') delete config[name];
  else config[name] = value;
}
const extraLines = process.env.EXTRA_CONFIG ? process.env.EXTRA_CONFIG + '\n' : '';
fs.writeFileSync(build + '/sdkconfig', (process.env.BASE_CONFIG ?? '') + Object.entries(config).map(([k, v]) => `${k}=${v}\n`).join('') + extraLines);
fs.copyFileSync(build + '/sdkconfig', signed + '/sdkconfig');
for (const [name, [, size]] of Object.entries(images)) fs.writeFileSync(signed + '/' + name, Buffer.alloc(size));
fs.copyFileSync(key, signed + '/secure_boot_public_key.pem');
fs.writeFileSync(signed + '/flash_args', '--flash-mode dio --flash-freq 80m --flash-size 32MB\n'
  + Object.entries(images).map(([name, [offset]]) => '0x' + offset.toString(16) + ' ' + name + '\n').join('')
  + (extra ? '0x30000 storage.bin\n' : ''));
const writeSums = () => fs.writeFileSync(signed + '/SHA256SUMS',
  [...Object.keys(images), 'secure_boot_public_key.pem', 'flash_args', 'sdkconfig'].filter(n => n !== omit)
    .map(n => createHash('sha256').update(fs.readFileSync(signed + '/' + n)).digest('hex') + '  ' + n + '\n').join(''));
writeSums();
// Detached RSA-PSS SHA-256 signature over SHA256SUMS by the release key (#57).
fs.rmSync(signed + '/SHA256SUMS.sig', { force: true });
if (!noSig) {
  execFileSync('openssl', ['dgst', '-sha256', '-sigopt', 'rsa_padding_mode:pss', '-sigopt', 'rsa_pss_saltlen:' + salt,
    '-sign', sigKey, '-out', signed + '/SHA256SUMS.sig', signed + '/SHA256SUMS']);
}
// An attacker who can rewrite a file and SHA256SUMS, but cannot re-sign it.
if (rewrite) {
  fs.appendFileSync(signed + '/' + rewrite, rewrite === 'flash_args' ? '' : 'x');
  if (rewrite === 'flash_args') fs.writeFileSync(signed + '/flash_args', fs.readFileSync(signed + '/flash_args', 'utf8').replace('0x17000', '0x18000'));
  writeSums();
}
if (tamper) fs.appendFileSync(signed + '/weather_station.bin', 'x');
// The sdkconfig the gate checks is changed after signing (another build's, or edited).
if (process.env.SDKCONFIG_AFTER) fs.appendFileSync(build + '/sdkconfig', process.env.SDKCONFIG_AFTER + '\n');
JS
}
write_build() { write_build_inner "$@"; }
# A verified backup is the manifest AND the flash image it describes (sha256 must match).
manifest() {
  printf 'whole-flash backup image' > "$tmp/unit/flash.bin"
  local sha=${4-$(shasum -a 256 "$tmp/unit/flash.bin" | cut -d' ' -f1)}
  printf '{"verified": %s, "usb_mode": "%s", "mac": "%s", "sha256": "%s"}\n' "${1:-true}" "${2:-USB-Serial/JTAG}" "${3-30:ed:a0:00:00:01}" "$sha" > "$tmp/unit/manifest.json"
}
common=(--build-dir "$b" --signed-dir "$sg" --signing-public-key "$tmp/sign-pub.pem" --backup-signing-public-key "$tmp/backup-pub.pem")
device=(--port /dev/cu.mock --record-dir "$tmp/unit" --execute)
fp() { shasum -a 256 "$1" | cut -c1-16; }
answers() { printf '%s\n' "I HAVE VERIFIED OFFLINE BACKUPS OF $(fp "$tmp/sign-pub.pem") AND $(fp "$tmp/backup-pub.pem")" "$@"; }
all_answers=('ERASE FLASH' 'BURN BLOCK_KEY0 XTS_AES_128_KEY' 'BURN BLOCK_KEY5 HMAC_UP' 'BURN BLOCK_KEY2 SECURE_BOOT_DIGEST0'
  'BURN BLOCK_KEY3 SECURE_BOOT_DIGEST1' 'BURN SPI_BOOT_CRYPT_CNT 1' 'BURN HARDENING' 'BURN REVOKE UNUSED'
  'BURN SECURE_BOOT_EN' 'PROTECT RD_DIS' yes 'FLASH SIGNED')
device_calls() { grep -c -E '^(espefuse|esptool)' "$CALLS" || true; }

# 1. The default is a dry run that never runs a device tool.
write_build; blank_state; : > "$CALLS"
out=$(node "$run" "${common[@]}" --record-dir "$tmp/plan")
[[ $(device_calls) == 0 ]] || fail 'dry run touched a device tool'
grep -q 'DRY RUN' <<<"$out" && [[ $(grep -c IRREVERSIBLE <<<"$out") == 9 ]] || fail 'dry run plan incomplete'
grep -q 'burn-key BLOCK_KEY5 .<KEY-PIPE>. HMAC_UP' <<<"$out" || fail 'HMAC step missing from plan'
if grep -q ENABLE_SECURITY_DOWNLOAD <<<"$out"; then fail 'plan must never switch to Secure Download Mode'; fi

# 2. Host-side refusals happen before any device command, even with --execute.
refuse() { # refuse NAME SETUP...
  local name=$1; shift
  write_build; manifest; blank_state; : > "$CALLS"
  if (run_prefix=(); eval "$*" && answers "${all_answers[@]}" | node ${run_prefix[@]+"${run_prefix[@]}"} "$run" "${args[@]}") >/dev/null 2>&1; then fail "accepted: $name"; fi
  [[ $(device_calls) == 0 ]] || fail "device touched despite: $name"
}
base='args=("${common[@]}" "${device[@]}")'
refuse private-key "$base; args[5]=$tmp/sign.pem"
refuse ecdsa-signing-key "$base; args[5]=$tmp/ec-sign-pub.pem"
refuse gate-rejects "$base; export MOCK_GATE=reject"
refuse no-gate "$base; rm $tmp/repo/scripts/secure-build.mjs"; cp "$tmp/stub-gate.mjs" "$tmp/repo/scripts/secure-build.mjs"
refuse no-sdkconfig "$base; rm $b/sdkconfig"
refuse rom-download-disabled "$base; write_build CONFIG_SECURE_DISABLE_ROM_DL_MODE=y"
refuse allow-rd-dis "$base; write_build CONFIG_SECURE_BOOT_V2_ALLOW_EFUSE_RD_DIS=y"
refuse key-manager "$base; write_build CONFIG_SECURE_FLASH_ENCRYPTION_KEY_SOURCE_EFUSES="
refuse aes256 "$base; write_build CONFIG_SECURE_FLASH_ENCRYPTION_AES128="
refuse secure-download-mode "$base; write_build CONFIG_SECURE_ENABLE_SECURE_ROM_DL_MODE=y"
refuse wrong-hmac-slot "$base; write_build CONFIG_TEMPO_IDENTITY_HMAC_KEY_ID=2"
refuse wrong-target "$base; write_build 'CONFIG_IDF_TARGET=\"esp32s3\"'"
refuse table-offset-config "$base; write_build CONFIG_PARTITION_TABLE_OFFSET=0x8000"
refuse bootloader-overlap "$base; write_build BOOTLOADER_SIZE=0xF000"
refuse old-table-offset "$base; write_build TABLE_AT=0x8000"
refuse tampered-signed-image "$base; write_build TAMPER=1"
refuse unsigned-extra-image "$base; write_build EXTRA=1"
refuse unhashed-flash-args "$base; write_build OMIT_SUM=flash_args"
refuse unhashed-sdkconfig "$base; write_build OMIT_SUM=sdkconfig"
refuse sdkconfig-changed-after-signing "$base; SDKCONFIG_AFTER='# CONFIG_UNRELATED is not set' write_build"
refuse no-signed-set "$base; rm $sg/SHA256SUMS"
refuse unsigned-sums "$base; write_build NO_SIG=1"
refuse sums-wrong-pss-salt "$base; write_build SIG_SALT=20"
refuse sums-signed-by-other-key "$base; write_build SIG_KEY=$tmp/backup.pem"
refuse rewritten-partition-table "$base; write_build REWRITE=partition-table.bin"
refuse rewritten-flash-args "$base; write_build REWRITE=flash_args"
refuse other-release-key "$base; write_build RELEASE_KEY=$tmp/backup-pub.pem"
refuse no-backup-key "$base; args=(\"\${args[@]:0:6}\" \"\${args[@]:8}\")"
refuse same-backup-key "$base; args[7]=$tmp/sign-pub.pem"
refuse ecdsa-backup-key "$base; args[7]=$tmp/ec-sign-pub.pem"
refuse bad-signature "$base; export MOCK_BADSIG=weather_station.bin"
refuse no-backup "$base; rm $tmp/unit/manifest.json"
refuse unverified-backup "$base; manifest false"
refuse usb-otg "$base; manifest true USB-OTG"
# The backup image itself must still exist and match the manifest hash.
refuse backup-image-missing "$base; rm $tmp/unit/flash.bin"
refuse backup-image-changed "$base; printf x >> $tmp/unit/flash.bin"
refuse backup-without-hash "$base; manifest true USB-Serial/JTAG 30:ed:a0:00:00:01 ''"
refuse backup-malformed-hash "$base; manifest true USB-Serial/JTAG 30:ed:a0:00:00:01 nothex"
refuse unreviewed-chip "$base; args+=(--chip esp32s3)"
refuse no-port 'args=("${common[@]}" --record-dir "$tmp/unit" --execute)'
# Keys reach espefuse through /dev/fd/3 (macOS fdesc semantics): any other OS is refused.
not_mac='data:text/javascript,Object.defineProperty(process,"platform",{value:"linux"})'
refuse not-macos "$base; run_prefix=(--import '$not_mac')"
refuse not-macos-identity "args=(--extract-identity $tmp/none.log --out $tmp/x); run_prefix=(--import '$not_mac')"

# 3. A wrong signing-backup phrase stops before any device command.
write_build; manifest; blank_state; : > "$CALLS"
if printf 'yes\n' | node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1; then fail 'ran without backup phrase'; fi
[[ $(device_calls) == 0 ]] || fail 'device touched without backup phrase'

# 4. Chips that are already partly secured, or too old, are refused before burning.
for preset in DIS_DOWNLOAD_MANUAL_ENCRYPT ENABLE_SECURITY_DOWNLOAD SECURE_BOOT_KEY_REVOKE0 SECURE_BOOT_KEY_REVOKE1; do
  blank_state 3 "$preset"; : > "$CALLS"
  if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1; then fail "accepted preset $preset"; fi
  if grep -q -E 'burn|erase' "$CALLS"; then fail "burned despite $preset"; fi
done
blank_state 1; : > "$CALLS"
if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1; then fail 'accepted rev 1 chip'; fi

# 4a. The connected board must be the one that was backed up: its eFuse MAC must
# equal manifest.mac, or nothing destructive runs.
for scenario in swapped-board no-mac-in-backup; do
  write_build; blank_state; : > "$CALLS"
  case "$scenario" in
    swapped-board) manifest true USB-Serial/JTAG 30:ed:a0:00:00:99 ;;
    no-mac-in-backup) manifest true USB-Serial/JTAG '' ;;
  esac
  if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1; then fail "accepted $scenario"; fi
  grep -q 'MAC' "$tmp/out" || fail "$scenario not reported as a MAC problem: $(cat "$tmp/out")"
  if grep -q -E 'erase|burn|write-protect|write-flash' "$CALLS"; then fail "destructive command despite $scenario"; fi
done
manifest

# 4b. A digest slot that already holds a DIFFERENT digest is refused before any
# irreversible step; one that holds exactly the expected digest is skipped.
digest_hex() { shasum -a 256 "$1" | cut -c1-64; }
preset_digest() { # preset_digest BLOCK PURPOSE HEX
  node - "$EFUSE_STATE" "$@" <<'JS'
const fs = require('node:fs');
const [file, block, purpose, hex] = process.argv.slice(2);
const state = JSON.parse(fs.readFileSync(file, 'utf8'));
Object.assign(state[block], { raw_value: '0x' + hex, readable: true, writeable: false });
state['KEY_PURPOSE_' + block.at(-1)].value = purpose;
fs.writeFileSync(file, JSON.stringify(state));
JS
}
for slot in 'BLOCK_KEY2 SECURE_BOOT_DIGEST0' 'BLOCK_KEY3 SECURE_BOOT_DIGEST1'; do
  blank_state; preset_digest $slot "$(printf 'ab%.0s' $(seq 32))"; : > "$CALLS"
  if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1; then fail "accepted a foreign digest in ${slot% *}"; fi
  grep -q "${slot% *} already holds a different" "$tmp/out" || fail "foreign digest in ${slot% *} not reported: $(cat "$tmp/out")"
  if grep -q -E 'burn|erase|write-protect' "$CALLS"; then fail "burned despite a foreign digest in ${slot% *}"; fi
done
blank_state; preset_digest BLOCK_KEY2 SECURE_BOOT_DIGEST0 "$(digest_hex "$tmp/sign-pub.pem")"; : > "$CALLS"
matching=()
for a in "${all_answers[@]}"; do [[ "$a" == 'BURN BLOCK_KEY2 SECURE_BOOT_DIGEST0' ]] || matching+=("$a"); done
out=$(answers "${matching[@]}" | node "$run" "${common[@]}" "${device[@]}" 2>&1) || fail "matching digest re-run failed: $out"
if grep -q 'burn-key BLOCK_KEY2' "$CALLS"; then fail 'burned BLOCK_KEY2 again although it already held the expected digest'; fi
grep -q 'release Secure Boot public-key digest into BLOCK_KEY2 (SECURE_BOOT_DIGEST0): already done' <<<"$out" || fail 'matching digest not reported as done'
grep -q 'eFuses match the plan' <<<"$out" || fail 'matching digest run did not verify'

# 4b2. A key or digest block with the right purpose but not fully protected is only
# partly programmed: refuse before any burn instead of skipping it as done.
preset_block() { # preset_block BLOCK PURPOSE READ_PROTECTED(0|1) WRITEABLE(true|false) [HEX]
  node - "$EFUSE_STATE" "$@" <<'JS'
const fs = require('node:fs');
const [file, block, purpose, readProtected, writeable, hex] = process.argv.slice(2);
const state = JSON.parse(fs.readFileSync(file, 'utf8'));
const index = Number(block.at(-1));
Object.assign(state[block], { raw_value: '0x' + (hex || '0'), readable: readProtected !== '1', writeable: writeable === 'true' });
if (readProtected === '1') state.RD_DIS.raw_value = '0x' + (parseInt(state.RD_DIS.raw_value, 16) | 1 << index).toString(16);
state['KEY_PURPOSE_' + index].value = purpose;
fs.writeFileSync(file, JSON.stringify(state));
JS
}
release_digest=$(digest_hex "$tmp/sign-pub.pem")
for partial in 'BLOCK_KEY0 XTS_AES_128_KEY 1 true' 'BLOCK_KEY0 XTS_AES_128_KEY 0 false' \
  'BLOCK_KEY5 HMAC_UP 1 true' 'BLOCK_KEY5 HMAC_UP 0 false' \
  "BLOCK_KEY2 SECURE_BOOT_DIGEST0 0 true $release_digest" "BLOCK_KEY2 SECURE_BOOT_DIGEST0 1 false $release_digest"; do
  blank_state; preset_block $partial; : > "$CALLS"
  if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1; then fail "accepted a partly programmed block: $partial"; fi
  grep -q "${partial%% *} is only partly programmed" "$tmp/out" || fail "partial block not reported ($partial): $(cat "$tmp/out")"
  if grep -q -E 'burn|erase|write-protect|write-flash' "$CALLS"; then fail "destructive command despite a partial block: $partial"; fi
done

# 4b3. Only states this script can leave behind are resumable. A later irreversible
# eFuse set without everything before it, or a blank key block that can no longer
# be written, is refused before the erase or any burn.
preset_fuse() { # preset_fuse NAME HEX
  node -e 'const [f, n, v] = process.argv.slice(1), fs = require("fs"), s = JSON.parse(fs.readFileSync(f));
    s[n].raw_value = "0x" + v; fs.writeFileSync(f, JSON.stringify(s));' "$EFUSE_STATE" "$1" "$2"
}
keys_finished() {
  preset_block BLOCK_KEY0 XTS_AES_128_KEY 1 false; preset_block BLOCK_KEY5 HMAC_UP 1 false
  preset_block BLOCK_KEY2 SECURE_BOOT_DIGEST0 0 false "$release_digest"
  preset_block BLOCK_KEY3 SECURE_BOOT_DIGEST1 0 false "$(digest_hex "$tmp/backup-pub.pem")"
  journal 30:ed:a0:00:00:01 BLOCK_KEY0 BLOCK_KEY5 # as left by this script's own interrupted run
}
journal() { # journal MAC BLOCK... : the burn journal this script writes before each key burn
  local mac=$1; shift
  node -e 'const [f, mac, ...blocks] = process.argv.slice(1); require("fs").writeFileSync(f, JSON.stringify({ mac, blocks }))' \
    "$tmp/unit/key-burns.json" "$mac" "$@"
}
# A flash-encryption or HMAC key this script did not burn (no journal entry for this
# board) may be known to someone else: refuse instead of treating it as done.
for scenario in foreign-flash-key foreign-hmac-key journal-of-other-board journal-without-this-block; do
  blank_state
  case "$scenario" in
    foreign-flash-key) preset_block BLOCK_KEY0 XTS_AES_128_KEY 1 false ;;
    foreign-hmac-key) preset_block BLOCK_KEY5 HMAC_UP 1 false ;;
    journal-of-other-board) preset_block BLOCK_KEY0 XTS_AES_128_KEY 1 false; journal 30:ed:a0:00:00:99 BLOCK_KEY0 ;;
    journal-without-this-block) preset_block BLOCK_KEY5 HMAC_UP 1 false; journal 30:ed:a0:00:00:01 BLOCK_KEY0 ;;
  esac
  : > "$CALLS"
  if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1; then fail "accepted $scenario"; fi
  grep -q 'this script did not burn' "$tmp/out" || fail "$scenario not reported as a foreign key: $(cat "$tmp/out")"
  if grep -q -E 'burn|erase|write-protect|write-flash' "$CALLS"; then fail "destructive command despite $scenario"; fi
done
for scenario in secure-boot-on-blank-keys crypt-on-blank-keys hardening-on-blank-keys \
  secure-boot-on-before-crypt rd-dis-protected-before-secure-boot blank-key-write-protected blank-digest-write-protected; do
  blank_state
  case "$scenario" in
    secure-boot-on-blank-keys) preset_fuse SECURE_BOOT_EN 1 ;;
    crypt-on-blank-keys) preset_fuse SPI_BOOT_CRYPT_CNT 1 ;;
    hardening-on-blank-keys) preset_fuse DIS_PAD_JTAG 1 ;;
    secure-boot-on-before-crypt) keys_finished; preset_fuse SECURE_BOOT_EN 1 ;;
    rd-dis-protected-before-secure-boot) keys_finished; preset_fuse SPI_BOOT_CRYPT_CNT 1; preset_fuse WR_DIS 1 ;;
    blank-key-write-protected) preset_block BLOCK_KEY0 USER 0 false ;;
    blank-digest-write-protected) preset_block BLOCK_KEY3 USER 0 false ;;
  esac
  : > "$CALLS"
  if answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1; then fail "accepted $scenario"; fi
  grep -q 'failed-unit review' "$tmp/out" || fail "$scenario not sent to failed-unit review: $(cat "$tmp/out")"
  if grep -q -E 'burn|erase|write-protect|write-flash' "$CALLS"; then fail "destructive command despite $scenario"; fi
done
# A unit this script stopped after flash encryption (keys finished, in order) still resumes.
blank_state; keys_finished; preset_fuse SPI_BOOT_CRYPT_CNT 1; : > "$CALLS"
answers 'BURN HARDENING' 'BURN REVOKE UNUSED' 'BURN SECURE_BOOT_EN' 'PROTECT RD_DIS' yes 'FLASH SIGNED' \
  | node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1 || fail "in-order partial unit did not resume: $(cat "$tmp/out")"
if grep -q -E 'erase-flash|burn-key' "$CALLS"; then fail 'resume repeated the erase or a key burn'; fi

# 4c. A digest that reads back wrong straight after burning stops before flash
# encryption is enabled.
for block in BLOCK_KEY2 BLOCK_KEY3; do
  blank_state; : > "$CALLS"
  if answers "${all_answers[@]}" | MOCK_DIGEST_CORRUPT=$block node "$run" "${common[@]}" "${device[@]}" >"$tmp/out" 2>&1; then fail "continued after a bad $block read-back"; fi
  grep -q "$block read back" "$tmp/out" || fail "bad $block read-back not reported: $(cat "$tmp/out")"
  if grep -q -E 'SPI_BOOT_CRYPT_CNT|SECURE_BOOT_EN|write-protect' "$CALLS"; then fail "kept burning after a bad $block read-back"; fi
done

# 5. Full confirmed run: Espressif order, keys via pipe only, verify before flash.
blank_state; : > "$CALLS"; : > "$KEYS"
out=$(answers "${all_answers[@]}" | node "$run" "${common[@]}" "${device[@]}" 2>&1) || fail "full run failed: $out"
order=$(grep -o -E 'erase-flash|burn-key BLOCK_KEY[0-9]|SPI_BOOT_CRYPT_CNT 1|DIS_DIRECT_BOOT|REVOKE[0-9]|SECURE_BOOT_EN|write-protect-efuse RD_DIS|write-flash' "$CALLS" | tr '\n' ,)
[[ "$order" == 'erase-flash,burn-key BLOCK_KEY0,burn-key BLOCK_KEY5,burn-key BLOCK_KEY2,burn-key BLOCK_KEY3,SPI_BOOT_CRYPT_CNT 1,DIS_DIRECT_BOOT,REVOKE2,SECURE_BOOT_EN,write-protect-efuse RD_DIS,write-flash,' ]] || fail "wrong order: $order"
signed_real=$(cd "$sg" && pwd -P)
grep -q "write-flash --flash-mode dio --flash-freq 80m --flash-size 32MB --encrypt 0x2000 $signed_real/bootloader.bin 0x10000 $signed_real/partition-table.bin 0x17000 $signed_real/ota_data_initial.bin 0x20000 $signed_real/weather_station.bin" "$CALLS" || fail 'signed images not flashed at the secure layout offsets'
if grep 'write-flash' "$CALLS" | grep -q "$b"; then fail 'flashed an unsigned build image'; fi
[[ $(sort -u "$KEYS" | grep -c .) == 2 && $(grep -c . "$KEYS") == 2 ]] || fail "expected two distinct piped keys: $(cat $KEYS)"
while read -r key; do
  if grep -r -q "$key" "$tmp/unit" "$CALLS" <<<"$out"; then fail 'key material leaked to disk, log or output'; fi
  if grep -q "$key" <<<"$out"; then fail 'key printed'; fi
done < "$KEYS"
grep -q 'eFuses match the plan' <<<"$out" || fail 'verification not reported'
grep -q "^gate check-config $b/sdkconfig$" "$CALLS" || fail 'production config gate not run on the build sdkconfig'

# 6. Re-running a finished unit skips every burn.
: > "$CALLS"
answers yes 'FLASH SIGNED' | node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1 || fail 'rerun failed'
if grep -q -E 'burn|erase|write-protect' "$CALLS"; then fail 'rerun burned again'; fi

# 7. Stopping mid-way burns nothing further; resuming continues where it stopped.
blank_state; : > "$CALLS"
if answers 'ERASE FLASH' 'BURN BLOCK_KEY0 XTS_AES_128_KEY' 'no' | node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1; then fail 'continued after no'; fi
[[ $(grep -c burn "$CALLS") == 1 ]] || fail 'burned after a refused confirmation'
: > "$CALLS"
answers "${all_answers[@]:2}" | node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1 || fail 'resume failed'
if grep -q -E 'erase-flash|BLOCK_KEY0' "$CALLS"; then fail 'resume repeated finished steps'; fi

# 8. A burn that did not stick fails verification and the firmware is not flashed.
blank_state; : > "$CALLS"
if answers "${all_answers[@]}" | MOCK_STUCK=SECURE_BOOT_EN node "$run" "${common[@]}" "${device[@]}" >/dev/null 2>&1; then fail 'verification passed with SECURE_BOOT_EN unset'; fi
if grep -q write-flash "$CALLS"; then fail 'flashed after failed verification'; fi

# 9. Rehearsal on virtual eFuses never runs esptool.
blank_state; : > "$CALLS"
answers "${all_answers[@]:1:10}" | node "$run" "${common[@]}" --virtual-efuse "$tmp/virt.bin" --record-dir "$tmp/virt" --execute >/dev/null 2>&1 || fail 'virtual rehearsal failed'
if grep -q esptool "$CALLS"; then fail 'virtual rehearsal ran esptool'; fi
grep -q -- '--virt --path-efuse-file' "$CALLS" || fail 'virtual rehearsal used a port'

# 10. The real production gate from #57 accepts its own profile and refuses an extra
# insecure option. Uses the tree copy, or #57's branch until it is merged.
real_gate="$tmp/real-gate.mjs"
if [[ -f "$root/scripts/secure-build.mjs" ]]; then cp "$root/scripts/secure-build.mjs" "$real_gate"
elif git -C "$root" show origin/feat/release-signing:scripts/secure-build.mjs > "$real_gate" 2>/dev/null; then :
else rm -f "$real_gate"; fi
if [[ -f "$real_gate" ]]; then
  cp "$real_gate" "$tmp/repo/scripts/secure-build.mjs"
  # Path via the environment: as argv[1] the module would run its own CLI.
  base_config=$(GATE="$real_gate" node --input-type=module -e "
    const sb = await import(process.env.GATE);
    const lines = Object.entries(sb.REQUIRED).map(([k, v]) => k + '=' + v);
    lines.push('CONFIG_TEMPO_ENROLLMENT_URL=\"https://api.example.test/v1/device\"',
      'CONFIG_BOOTLOADER_APP_SECURE_VERSION=1', 'CONFIG_BOOTLOADER_APP_SEC_VER_SIZE_EFUSE_FIELD=16');
    console.log(lines.join('\n'));")
  BASE_CONFIG="$base_config"$'\n' write_build_inner; blank_state; : > "$CALLS"
  node "$run" "${common[@]}" --record-dir "$tmp/plan" >/dev/null 2>"$tmp/err" || fail "real #57 gate refused its own profile: $(cat "$tmp/err")"
  BASE_CONFIG="$base_config"$'\n' EXTRA_CONFIG=CONFIG_SECURE_BOOT_ALLOW_JTAG=y write_build_inner
  if node "$run" "${common[@]}" --record-dir "$tmp/plan" >/dev/null 2>"$tmp/err"; then fail 'real #57 gate accepted ALLOW_JTAG'; fi
  grep -q 'check-config rejected' "$tmp/err" || fail "insecure option not refused by the gate: $(cat "$tmp/err")"
  echo 'Real #57 production gate: own profile accepted, extra insecure option refused.'
else
  echo 'NOTE: scripts/secure-build.mjs (#57) not available; real-gate check runs once #57 is merged.'
fi

# 11. Identity extraction from a boot log.
id=$(openssl pkey -pubin -in "$tmp/id-pub.pem" -outform DER | shasum -a 256 | cut -c1-32)
log() { { printf 'I (812) boot: ESP-IDF\n\033[0;32mI (1200) identity: Manufacturing PUBLIC identity for %s:\r\n' "$1"; sed 's/$/\r/' "$tmp/id-pub.pem"; printf '\033[0m\n'; } ; }
log "$id" > "$tmp/boot.log"; log "$id" >> "$tmp/boot.log"
out=$(node "$run" --extract-identity "$tmp/boot.log" --out "$tmp/identity")
cmp -s "$tmp/identity/identity-public.pem" "$tmp/id-pub.pem" || fail 'extracted key differs'
grep -q "Hostname:  d-$id.tempo.tinyrobotcompany.io" <<<"$out" || fail 'hostname not printed'
[[ $(tail -1 <<<"$out" | base64 -d) == "$(cat "$tmp/id-pub.pem")" ]] || fail 'base64 workflow input wrong'
log 00000000000000000000000000000000 > "$tmp/bad.log"
if node "$run" --extract-identity "$tmp/bad.log" --out "$tmp/x" >/dev/null 2>&1; then fail 'accepted mismatched device ID'; fi
{ log "$id"; echo 'PRIVATE KEY'; } > "$tmp/bad.log"
if node "$run" --extract-identity "$tmp/bad.log" --out "$tmp/x" >/dev/null 2>&1; then fail 'accepted log mentioning PRIVATE'; fi
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 2>/dev/null | openssl pkey -pubout > "$tmp/other.pem"
other=$(openssl pkey -pubin -in "$tmp/other.pem" -outform DER | shasum -a 256 | cut -c1-32)
{ log "$id"; printf 'Manufacturing PUBLIC identity for %s:\n' "$other"; cat "$tmp/other.pem"; } > "$tmp/bad.log"
if node "$run" --extract-identity "$tmp/bad.log" --out "$tmp/x" >/dev/null 2>&1; then fail 'accepted two identities'; fi
echo 'PASS: factory lockdown dry run, refusals, order, piped keys, resume, verification and identity extraction'
