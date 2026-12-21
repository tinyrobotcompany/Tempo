#!/usr/bin/env bash
# Cutover C6b: the Python Container Apps service is deleted, so its one-off delete
# step, list and script are gone and the deploy workflow no longer runs or previews them.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
fail() { echo "FAIL: $*" >&2; exit 1; }
for file in infra/certificates/retire.json scripts/infrastructure/retire.sh; do
  [[ ! -e "$root/$file" ]] || fail "$file still exists"
done
! grep -qi 'retire' "$root/.github/workflows/infrastructure-deploy.yaml" || fail 'the deploy workflow still previews or runs the retire step'
echo 'PASS: the Python delete step, list and script are gone'
