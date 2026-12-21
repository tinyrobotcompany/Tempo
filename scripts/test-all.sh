#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ "${TEMPO_TEST_LOGGING:-0}" != 1 ]]; then
  mkdir -p build-host/test-results
  TEMPO_TEST_LOGGING=1 bash "$0" "$@" 2>&1 | tee build-host/test-results/latest.log
  exit "${PIPESTATUS[0]}"
fi
echo "Tempo host validation started $(date -u +%Y-%m-%dT%H:%M:%SZ)"
for tool in cc cmake node python3.14 openssl actionlint; do
  command -v "$tool" >/dev/null || { echo "Missing required test tool: $tool (full suite requires macOS)." >&2; exit 1; }
done
# macOS ships LibreSSL as openssl; the certificate tests need OpenSSL 3 (brew install openssl@3).
openssl_version="$(openssl version)"
[[ "$openssl_version" =~ ^OpenSSL\ ([3-9]|[1-9][0-9])\. ]] || {
  echo "openssl must be OpenSSL 3 or later (found: $openssl_version); put Homebrew's openssl@3 first on PATH." >&2
  exit 1
}
node scripts/release.mjs check
node scripts/prepare-tests.mjs
source build-host/test-env.sh
# CI runs the .NET backend in its own step.
if [[ "${TEMPO_CERTIFICATES_SEPARATE_JOB:-0}" != 1 ]]; then
  bash scripts/test-backend.sh
fi
command -v uv >/dev/null || { echo 'Missing required CAD test tool: uv.' >&2; exit 1; }
uv run --project mechanical/cad --frozen pytest mechanical/cad/tests
bash scripts/test-coverage.sh
LLVM_PROFILE_FILE="$PWD/build-host/coverage/asan-%p.profraw" bash scripts/test-map-asan.sh
node --test .github/scripts/*.test.mjs
for suite in .github/scripts/*.test.sh; do bash "$suite"; done
actionlint .github/workflows/*.yaml .github/workflows/*.yml
echo 'All Tempo tests passed.'
