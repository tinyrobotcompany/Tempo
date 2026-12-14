#!/usr/bin/env bash
# Tests scripts/certificate-image.sh, the .NET backend package build (design 6.3),
# with mocked dotnet, git and gh: real zip and sha256sum, no network, no Azure.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/repo/scripts" "$tmp/repo/backend/src/Tempo.Certificates.Api" "$tmp/repo/backend/src/Tempo.Certificates.Worker" "$tmp/bin"
cp "$root/scripts/certificate-image.sh" "$tmp/repo/scripts/"
cat > "$tmp/bin/git" <<'MOCK'
#!/usr/bin/env bash
[[ "$1" == rev-parse ]] && echo "$GITHUB_SHA"
MOCK
cat > "$tmp/bin/dotnet" <<'MOCK'
#!/usr/bin/env bash
echo "$*" >> "$CALLS"
[[ "${MOCK_PUBLISH_FAIL:-0}" == 0 ]] || exit 1
[[ "$1" == publish && "$*" == *'-c Release'* && "$*" == *'-r linux-x64'* && "$*" == *'--self-contained false'* ]] || exit 90
[[ "$*" == *'-p:ContinuousIntegrationBuild=true'* && "$*" == *'-p:Deterministic=true'* && "$*" == *'-p:RestoreLockedMode=true'* ]] || exit 91
out=${*: -1}
mkdir -p "$out"
echo '{"version":"2.0"}' > "$out/host.json"
[[ "${MOCK_NO_METADATA:-0}" == 1 ]] || echo '[]' > "$out/functions.metadata"
echo "$2" > "$out/app.dll"
# Build outputs carry the build time; the package must not depend on it.
touch -t "${MOCK_MTIME:-202601010000}" "$out"/*
MOCK
cat > "$tmp/bin/gh" <<'MOCK'
#!/usr/bin/env bash
echo "gh $*" >> "$CALLS"
[[ "${MOCK_GH_FAIL:-0}" == 0 ]] || exit 1
[[ "$1 $2 $3" == "release create backend-package-123" && "$*" == *'--prerelease'* && "$*" == *"--target $GITHUB_SHA"* ]] || exit 92
for asset in device-api.zip worker.zip SHA256SUMS; do [[ "$*" == *"build-host/backend-package/$asset"* ]] || exit 93; done
MOCK
chmod +x "$tmp/bin/"*
export PATH="$tmp/bin:$PATH" CALLS="$tmp/calls"
export GITHUB_ACTIONS=true GITHUB_EVENT_NAME=push GITHUB_REF=refs/heads/main GITHUB_REPOSITORY=tinyrobotcompany/Tempo
export GITHUB_SHA=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa GITHUB_RUN_ID=123 GITHUB_STEP_SUMMARY="$tmp/summary"
out="$tmp/repo/build-host/backend-package"
run="$tmp/repo/scripts/certificate-image.sh"

bash "$run"
(cd "$out" && sha256sum -c SHA256SUMS >/dev/null)
[[ $(cut -d' ' -f3 "$out/SHA256SUMS" | tr '\n' ' ') == 'device-api.zip worker.zip ' ]]
grep -q ' host.json$' <<< "$(unzip -l "$out/device-api.zip")"
grep -q ' functions.metadata$' <<< "$(unzip -l "$out/worker.zip")"
grep -q 'Tempo.Certificates.Worker' <<< "$(unzip -p "$out/worker.zip" app.dll)"
grep -q "$(sha256sum "$out/SHA256SUMS" | cut -d' ' -f1)" "$tmp/summary"
grep -q 'backend-package-123' "$tmp/summary"
# Deterministic: the same inputs give the same package hashes.
first=$(cat "$out/SHA256SUMS")
MOCK_MTIME=202602020202 bash "$run"
[[ $(cat "$out/SHA256SUMS") == "$first" ]] || { echo 'Package is not reproducible' >&2; exit 1; }

for scenario in wrong-branch wrong-repository bad-run waveform publish-fails no-metadata release-fails; do
  rm -rf "$out" "$CALLS"
  case "$scenario" in
    wrong-branch) export GITHUB_REF=refs/heads/feature/test ;;
    wrong-repository) export GITHUB_REPOSITORY=someone/Tempo ;;
    bad-run) export GITHUB_RUN_ID='1;id' ;;
    waveform) printf 'WAVEFORM-DEVICE-V1' > "$tmp/repo/backend/src/Tempo.Certificates.Api/Legacy.cs" ;;
    publish-fails) export MOCK_PUBLISH_FAIL=1 ;;
    no-metadata) export MOCK_NO_METADATA=1 ;;
    release-fails) export MOCK_GH_FAIL=1 ;;
  esac
  if bash "$run" 2>/dev/null; then echo "Unexpected success: $scenario" >&2; exit 1; fi
  if [[ "$scenario" != release-fails ]] && grep -q '^gh ' "$CALLS" 2>/dev/null; then echo "Released despite: $scenario" >&2; exit 1; fi
  if [[ "$scenario" == wrong-* || "$scenario" == bad-run || "$scenario" == waveform ]] && [[ -e "$CALLS" ]]; then echo "Built despite: $scenario" >&2; exit 1; fi
  unset MOCK_PUBLISH_FAIL MOCK_NO_METADATA MOCK_GH_FAIL
  rm -f "$tmp/repo/backend/src/Tempo.Certificates.Api/Legacy.cs"
  export GITHUB_REF=refs/heads/main GITHUB_REPOSITORY=tinyrobotcompany/Tempo GITHUB_RUN_ID=123
done
echo 'PASS: reproducible backend package, release assets, context, Waveform, publish and release guards'
